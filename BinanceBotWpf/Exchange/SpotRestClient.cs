using BinanceBotWpf.Models;
using BinanceBotWpf.Services;
using Newtonsoft.Json.Linq;
using Polly;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BinanceBotWpf.Exchange
{
    public class SpotRestClient : IDisposable, IBinanceRestClient, Services.IBinanceClient
    {
        private readonly string _apiKey;
        private readonly string _apiSecret;
        private readonly HttpClient _httpClient;
        private long _serverTimeOffset = 0;
        private readonly bool _useTestnet;
        private JObject _exchangeInfo;
        private DateTime _exchangeInfoExpiry = DateTime.MinValue;
        private readonly SemaphoreSlim _exchangeInfoLock = new (1, 1);
        private readonly ConcurrentDictionary<string, decimal> _stepSizeCache = new ();
        private readonly ConcurrentDictionary<string, decimal> _minNotionalCache = new ();
        private readonly ConcurrentDictionary<string, (decimal Price, DateTime Expiry)> _priceCache = new ();
        private decimal _cachedBalance;
        private DateTime _balanceCacheExpiry = DateTime.MinValue;
        private readonly SemaphoreSlim _balanceLock = new (1, 1);
        private readonly SemaphoreSlim _dustLock = new (1, 1);
        private JArray _dustCache = null;
        private DateTime _dustCacheTime = DateTime.MinValue;
        private const int PriceCacheSeconds = 5;
        private const int BalanceCacheSeconds = 10;

        public event Action<string> OnLogGenerated;
        public string LastOrderError { get; private set; }
        public bool IsTestnet => _useTestnet;

        private void Log(string message) => OnLogGenerated?.Invoke (message);

        private static string TruncateLog(string s, int maxLen = 200) =>
            string.IsNullOrEmpty (s) ? "" : ( s.Length <= maxLen ? s : s.Substring (0, maxLen) + "..." );

        private Uri MakeUri(string path)
        {
            return new Uri (_httpClient.BaseAddress, path);
        }

        private static string NormalizeSymbol(string symbol)
        {
            return symbol?.Trim ().ToUpperInvariant () ?? string.Empty;
        }

        private readonly SemaphoreSlim _rateLimiter = new (10, 10);
        private readonly Queue<DateTime> _requestTimes = new ();
        private readonly int _maxRequestsPerSecond = 10;
        private readonly int _maxWeightPerMinute = 1200;
        private int _currentWeight = 0;
        private DateTime _weightResetTime = DateTime.UtcNow;
        private readonly SemaphoreSlim _throttleLock = new (1, 1);
        private readonly SemaphoreSlim _requestQueueLock = new (1, 1);

        public SpotRestClient(string apiKey, string apiSecret, bool useTestnet = false)
        {
            _apiKey = apiKey;
            _apiSecret = apiSecret;
            _useTestnet = useTestnet;

            // ИСПРАВЛЕНИЕ: Правильная SSL валидация
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (sender, cert, chain, sslPolicyErrors) =>
                {
#if DEBUG
                    if (sslPolicyErrors != System.Net.Security.SslPolicyErrors.None)
                    {
                        Log ($"⚠️ SSL Warning (DEBUG): {sslPolicyErrors}");
                    }
                    return true;
#else
                    if (sslPolicyErrors == System.Net.Security.SslPolicyErrors.None)
                        return true;
                    Log($"⚠️ SSL Error: {sslPolicyErrors}");
                    return false;
#endif
                },
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
            };

            _httpClient = new HttpClient (handler);
            _httpClient.Timeout = TimeSpan.FromSeconds (30);
            _httpClient.BaseAddress = new Uri (useTestnet ? "https://testnet.binance.vision" : "https://api.binance.com");
            _httpClient.DefaultRequestHeaders.Add ("X-MBX-APIKEY", _apiKey);
            _httpClient.DefaultRequestHeaders.Add ("Accept", "application/json");
            _httpClient.DefaultRequestHeaders.Add ("User-Agent", "BinanceBotWpf/1.0");
        }

        private long GetTimestamp() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds () + _serverTimeOffset;

        private DateTime _lastSyncTime = DateTime.MinValue;
        private readonly SemaphoreSlim _syncLock = new (1, 1);
        private DateTime _lastDustErrorTime = DateTime.MinValue;
        private string _lastDustError = string.Empty;

        private async Task EnsureTimeSyncedAsync()
        {
            if (( DateTime.UtcNow - _lastSyncTime ).TotalMinutes < 5) return;
            await _syncLock.WaitAsync ();
            try
            {
                if (( DateTime.UtcNow - _lastSyncTime ).TotalMinutes < 5) return;
                await SyncTimeAsync ();
                _lastSyncTime = DateTime.UtcNow;
            }
            finally { _syncLock.Release (); }
        }

        private async Task ResyncAndRetryAsync()
        {
            Log ("🔄 Пересинхронизация времени из-за -1021 ошибки...");
            await _syncLock.WaitAsync ();
            try
            {
                _serverTimeOffset = 0;
                await SyncTimeAsync ();
                _lastSyncTime = DateTime.UtcNow;
            }
            finally { _syncLock.Release (); }
        }

        public async Task SyncTimeAsync()
        {
            try
            {
                var response = await _httpClient.GetStringAsync ("/api/v3/time");
                long serverTime = JObject.Parse (response)["serverTime"].Value<long> ();
                _serverTimeOffset = serverTime - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ();
                Log ($"✅ Время синхронизировано. Смещение: {_serverTimeOffset}ms");
            }
            catch (HttpRequestException ex)
            {
                Log ($"⚠️ Ошибка синхронизации времени (HTTP): {ex.Message}. Используется локальное время.");
                _serverTimeOffset = 0;
            }
            catch (Exception ex)
            {
                Log ($"⚠️ Неожиданная ошибка при синхронизации времени: {ex.Message}");
                _serverTimeOffset = 0;
            }
        }

        // SendWithRetryAsync — retry с использованием Polly для transient errors
        private async Task<HttpResponseMessage> SendWithRetryAsync(HttpRequestMessage request, int maxRetries = 3)
        {
            string originalBody = null;
            if (request.Content != null)
                originalBody = await request.Content.ReadAsStringAsync ();

            var policy = Policy<HttpResponseMessage>
                .Handle<HttpRequestException> ()
                .Or<TaskCanceledException> ()
                .OrResult (r => (int)r.StatusCode == 429 || (int)r.StatusCode == 418)
                .WaitAndRetryAsync (
                    maxRetries,
                    retryAttempt => TimeSpan.FromMilliseconds (Math.Min (1000 * Math.Pow (2, retryAttempt - 1), 32000)),
                    onRetry: (outcome, delay, retryAttempt, context) =>
                    {
                        string msg = outcome.Exception != null
                            ? outcome.Exception.Message
                            : $"Status {(int)outcome.Result.StatusCode}";
                        Log ($"Повтор {retryAttempt}/{maxRetries} через {delay.TotalMilliseconds:F0}ms ({msg})");
                    });

            var context = new Context ();
            return await policy.ExecuteAsync (async (ctx) =>
                {
                    await ThrottleAsync ();
                    await EnsureTimeSyncedAsync ();
                    var attemptRequest = CloneRequest (request, originalBody);
                    var response = await _httpClient.SendAsync (attemptRequest);

                    if (!response.IsSuccessStatusCode)
                    {
                        string body = await response.Content.ReadAsStringAsync ();
                        if (body.Contains ("-1021"))
                        {
                            Log ($"⚠️ Timestamp -1021. Пересинхронизация и повтор");

                            await ResyncAndRetryAsync ();
                            throw new HttpRequestException ("Timestamp error -1021");
                        }
                    }

                    return response;
                }, context);
        }

        private HttpRequestMessage CloneRequest(HttpRequestMessage original, string body)
        {
            var clone = new HttpRequestMessage (original.Method, original.RequestUri);
            if (body != null)
                clone.Content = new StringContent (body, Encoding.UTF8,
                    original.Content?.Headers.ContentType?.MediaType ?? "application/x-www-form-urlencoded");
            clone.Version = original.Version;
            foreach (var header in original.Headers)
                clone.Headers.Add (header.Key, header.Value);
            return clone;
        }

        public async Task<JObject> PlaceOrder(string symbol, string side, string type, decimal quantity)
        {
            string sym = NormalizeSymbol (symbol);
            try
            {
                string query = $"symbol={sym}&side={side}&type={type}&quantity={quantity.ToString (CultureInfo.InvariantCulture)}&timestamp={GetTimestamp ()}";
                string signature = CreateSignature (query);
                var content = new StringContent ($"{query}&signature={signature}", Encoding.UTF8, "application/x-www-form-urlencoded");
                var request = new HttpRequestMessage (HttpMethod.Post, "/api/v3/order") { Content = content };
                var response = await SendWithRetryAsync (request);
                string body = await response.Content.ReadAsStringAsync ();

                if (response.IsSuccessStatusCode)
                {
                    LastOrderError = null;
                    return JObject.Parse (body);
                }
                else
                {
                    LastOrderError = body;
                    Log ($"PlaceOrder ERROR for {symbol}: {response.StatusCode} - {body}");
                    return null;
                }
            }
            catch (Exception ex)
            {
                LastOrderError = ex.Message;
                Log ($"PlaceOrder EXCEPTION: {ex.Message}");
                return null;
            }
        }

        public async Task<List<JObject>> GetAllOrdersAsync(string symbol, long startTime = 0, long endTime = 0, int limit = 500)
        {
            string sym = NormalizeSymbol (symbol);
            try
            {
                long timestamp = GetTimestamp ();
                string query = $"symbol={sym}&timestamp={timestamp}&limit={limit}";
                if (startTime > 0) query += $"&startTime={startTime}";
                if (endTime > 0) query += $"&endTime={endTime}";
                string signature = CreateSignature (query);
                var request = new HttpRequestMessage (HttpMethod.Get, MakeUri ($"/api/v3/allOrders?{query}&signature={signature}"));
                var response = await SendWithRetryAsync (request);
                string body = await response.Content.ReadAsStringAsync ();
                if (response.IsSuccessStatusCode)
                {
                    return JArray.Parse (body).ToObject<List<JObject>> ();
                }
                Log ($"GetAllOrders error for {symbol}: {body}");
                return null;
            }
            catch (Exception ex)
            {
                Log ($"GetAllOrders exception: {ex.Message}");
                return null;
            }
        }

        public async Task<bool> ConvertDustToBnbAsync(List<string> assetIds)
        {
            if (assetIds == null || assetIds.Count == 0) return false;
            try
            {
                string assets = string.Join (",", assetIds);
                long timestamp = GetTimestamp ();
                string query = $"asset={assets}&timestamp={timestamp}";
                string signature = CreateSignature (query);
                var content = new StringContent ($"{query}&signature={signature}", Encoding.UTF8, "application/x-www-form-urlencoded");
                var request = new HttpRequestMessage (HttpMethod.Post, "/sapi/v1/asset/dust") { Content = content };
                var response = await SendWithRetryAsync (request);
                string json = await response.Content.ReadAsStringAsync ();
                if (response.IsSuccessStatusCode)
                {
                    Log ($"Dust conversion success");
                    return true;
                }
                Log ($"Dust conversion error: {TruncateLog (json)}");
            }
            catch (Exception ex) { Log ($"ConvertDustToBnb exception: {ex.Message}"); }
            return false;
        }

        public async Task<bool> ConvertDustToUsdcAsync(List<string> assetIds = null)
        {
            try
            {
                if (assetIds == null || assetIds.Count == 0)
                {
                    var dustAssetIds = await GetDustAssetsAsync ();
                    if (dustAssetIds == null) dustAssetIds = new List<string> ();
                    assetIds = dustAssetIds;
                }

                // BNB→BNB конвертировать бессмысленно, и Binance может отклонить весь запрос.
                // Освободившийся/имеющийся BNB всё равно продаём в USDC ниже.
                assetIds = assetIds.Where (id => !string.Equals (id, "BNB", StringComparison.Ordinal)).ToList ();

                bool dustConverted = assetIds.Count > 0 && await ConvertDustToBnbAsync (assetIds);

                decimal bnbBalance = await GetAccountBalanceAsync ("BNB");
                if (bnbBalance < 0.001m) return dustConverted;
                var klines = await GetKlinesAsync ("BNBUSDC", "5m", 1);
                if (klines == null || klines.Count == 0) return dustConverted;
                decimal price = klines.Last ().Close;
                decimal step = await GetStepSizeAsync ("BNBUSDC");
                decimal qty = Math.Floor (bnbBalance / step) * step;
                if (qty <= 0) return dustConverted;
                var order = await PlaceOrder ("BNBUSDC", "SELL", "MARKET", qty);
                if (order != null)
                {
                    Log ($"✅ Sold {qty} BNB for USDC");
                    return true;
                }
                return dustConverted;
            }
            catch (Exception ex)
            {
                Log ($"ConvertDustToUsdcAsync error: {ex.Message}");
                return false;
            }
        }

        public async Task<List<string>> GetDustAssetsAsync(List<string> assets = null)
        {
            try
            {
                // Кэш на 5 минут — пыль не меняется каждую секунду
                await _dustLock.WaitAsync ();
                try
                {
                    if (_dustCache != null && DateTime.UtcNow - _dustCacheTime < TimeSpan.FromMinutes (5))
                        return _dustCache.ToObject<List<string>> ();
                }
                finally { _dustLock.Release (); }

                // Binance: POST /sapi/v1/asset/dust-btc — список активов, конвертируемых в BNB.
                // Параметров, кроме timestamp/signature, не принимает; ответ:
                // { "details": [{ "asset": "ADA", "amountFree": "...", ... }], ... }
                long timestamp = GetTimestamp ();
                string query = $"timestamp={timestamp}";
                string signature = CreateSignature (query);

                var content = new StringContent ($"{query}&signature={signature}", Encoding.UTF8, "application/x-www-form-urlencoded");
                var request = new HttpRequestMessage (HttpMethod.Post, "/sapi/v1/asset/dust-btc") { Content = content };
                request.Headers.Add ("X-MBX-APIKEY", _apiKey);
                var response = await SendWithRetryAsync (request);
                string json = await response.Content.ReadAsStringAsync ();

                if (response.IsSuccessStatusCode)
                {
                    var result = JObject.Parse (json);
                    var details = result["details"] as JArray;
                    var assetIds = new JArray ();
                    if (details != null)
                    {
                        foreach (var d in details)
                        {
                            string asset = d["asset"]?.ToString ();
                            if (!string.IsNullOrEmpty (asset))
                                assetIds.Add (asset);
                        }
                    }

                    await _dustLock.WaitAsync ();
                    try
                    {
                        _dustCache = assetIds;
                        _dustCacheTime = DateTime.UtcNow;
                    }
                    finally { _dustLock.Release (); }
                    return assetIds.ToObject<List<string>> ();
                }

                // Ошибку кэшируем на 5 мин, лог — не чаще раза в 30 мин
                await _dustLock.WaitAsync ();
                try
                {
                    _dustCache = new JArray ();
                    _dustCacheTime = DateTime.UtcNow;
                }
                finally { _dustLock.Release (); }

                if (DateTime.UtcNow - _lastDustErrorTime > TimeSpan.FromMinutes (30) || json != _lastDustError)
                {
                    Log ($"GetDustAssets error: {TruncateLog (json)}");
                    _lastDustErrorTime = DateTime.UtcNow;
                    _lastDustError = json;
                }
            }
            catch (Exception ex) { Log ($"GetDustAssets exception: {ex.Message}"); }
            return new List<string> ();
        }

        public async Task<bool> RedeemFlexibleEarnWithWaitAsync(string asset, decimal amount, int maxWaitSeconds = 60)
        {
            try
            {
                Log ($"DEBUG: Попытка выкупа {amount} {asset} из Earn");

                var earnPositions = await GetFlexibleEarnBalanceAsync ();
                if (earnPositions == null || earnPositions.Count == 0)
                {
                    Log ($"❌ Нет позиций в Earn для {asset}");
                    return false;
                }

                var targetPosition = earnPositions.FirstOrDefault (p => p["asset"]?.ToString () == asset);
                if (targetPosition == null)
                {
                    Log ($"❌ Не найдена Earn-позиция для {asset}");
                    return false;
                }

                decimal availableInEarn = decimal.Parse (targetPosition["totalAmount"]?.ToString () ?? "0", CultureInfo.InvariantCulture);
                Log ($"DEBUG: Доступно в Earn: {availableInEarn}, требуется: {amount}");

                if (availableInEarn < amount - 0.000001m)
                {
                    Log ($"⚠️ В Earn недостаточно {asset}: доступно {availableInEarn}, требуется {amount}");
                    return false;
                }

                string productId = targetPosition["productId"]?.ToString ();
                if (string.IsNullOrEmpty (productId))
                {
                    Log ($"❌ Не найден productId для {asset}");
                    return false;
                }

                Log ($"DEBUG: productId = {productId}");

                long timestamp = GetTimestamp ();
                int recvWindow = 5000;
                string query = $"productId={productId}&amount={amount.ToString (CultureInfo.InvariantCulture)}&destAccount=SPOT&timestamp={timestamp}&recvWindow={recvWindow}";
                string signature = CreateSignature (query);

                var content = new StringContent ($"{query}&signature={signature}", Encoding.UTF8, "application/x-www-form-urlencoded");
                var request = new HttpRequestMessage (HttpMethod.Post, "/sapi/v1/simple-earn/flexible/redeem") { Content = content };
                request.Headers.Add ("X-MBX-APIKEY", _apiKey);

                var response = await SendWithRetryAsync (request);
                string json = await response.Content.ReadAsStringAsync ();

                Log ($"DEBUG Redeem response: {TruncateLog (json)}");

                if (!response.IsSuccessStatusCode)
                {
                    Log ($"❌ Ошибка выкупа {asset}: HTTP {response.StatusCode}");
                    return false;
                }

                // Ожидаем зачисления на спот
                decimal initialSpot = await GetAccountBalanceAsync (asset);
                for (int i = 0; i < maxWaitSeconds / 2; i++)
                {
                    await Task.Delay (2000);
                    decimal spotBalance = await GetAccountBalanceAsync (asset);
                    if (spotBalance >= initialSpot + amount - 0.000001m)
                    {
                        Log ($"✅ Выкуп {amount} {asset} подтверждён. Баланс на споте: {spotBalance}");
                        return true;
                    }

                    var freshEarn = await GetFlexibleEarnBalanceAsync ();
                    var freshPos = freshEarn?.FirstOrDefault (p => p["asset"]?.ToString () == asset);
                    if (freshPos != null)
                    {
                        decimal remaining = decimal.Parse (freshPos["totalAmount"]?.ToString () ?? "0", CultureInfo.InvariantCulture);
                        if (availableInEarn - remaining >= amount - 0.000001m)
                        {
                            Log ($"✅ Выкуп {amount} {asset} подтверждён (Earn уменьшился с {availableInEarn} до {remaining})");
                            return true;
                        }
                    }
                }

                Log ($"⚠️ Таймаут {maxWaitSeconds} сек: выкуп {amount} {asset} не подтверждён. Спот баланс: {await GetAccountBalanceAsync (asset)}");
                return false;
            }
            catch (Exception ex)
            {
                Log ($"❌ Исключение при выкупе {asset}: {ex.Message}");
                return false;
            }
        }

        public async Task<JObject> PlaceOcoOrder(string symbol, decimal quantity, decimal stopPrice, decimal limitPrice)
        {
            string sym = NormalizeSymbol (symbol);
            try
            {
                long timestamp = GetTimestamp ();
                decimal tickSize = await GetTickSizeAsync (sym);
                decimal roundedLimitPrice = Math.Round (limitPrice / tickSize) * tickSize;
                decimal roundedStopPrice = Math.Round (stopPrice / tickSize) * tickSize;
                string query = $"symbol={sym}&side=SELL&quantity={quantity.ToString (CultureInfo.InvariantCulture)}" +
                               $"&price={roundedLimitPrice.ToString (CultureInfo.InvariantCulture)}" +
                               $"&stopPrice={roundedStopPrice.ToString (CultureInfo.InvariantCulture)}" +
                               $"&timestamp={timestamp}";
                string signature = CreateSignature (query);
                var content = new StringContent ($"{query}&signature={signature}", Encoding.UTF8, "application/x-www-form-urlencoded");
                var request = new HttpRequestMessage (HttpMethod.Post, "/api/v3/order/oco") { Content = content };
                var response = await SendWithRetryAsync (request);
                string body = await response.Content.ReadAsStringAsync ();
                if (response.IsSuccessStatusCode)
                {
                    LastOrderError = null;
                    return JObject.Parse (body);
                }
                else
                {
                    LastOrderError = body;
                    Log ($"PlaceOcoOrder ERROR for {symbol}: {response.StatusCode} - {body}");
                    return null;
                }
            }
            catch (Exception ex)
            {
                LastOrderError = ex.Message;
                Log ($"PlaceOcoOrder EXCEPTION: {ex.Message}");
                return null;
            }
        }

        public async Task<bool> CancelOcoOrder(string symbol, long orderListId)
        {
            string sym = NormalizeSymbol (symbol);
            try
            {
                long timestamp = GetTimestamp ();
                string query = $"symbol={sym}&orderListId={orderListId}&timestamp={timestamp}";
                string signature = CreateSignature (query);
                var request = new HttpRequestMessage (HttpMethod.Delete, MakeUri ($"/api/v3/orderList?{query}&signature={signature}"));
                var response = await SendWithRetryAsync (request);
                string body = await response.Content.ReadAsStringAsync ();
                if (response.IsSuccessStatusCode)
                {
                    Log ($"OCO order {orderListId} cancelled");
                    return true;
                }
                else
                {
                    Log ($"CancelOcoOrder error: {body}");
                    return false;
                }
            }
            catch (Exception ex)
            {
                Log ($"CancelOcoOrder exception: {ex.Message}");
                return false;
            }
        }

        public async Task<JObject> PlaceLimitOrder(string symbol, string side, decimal quantity, decimal price)
        {
            string sym = NormalizeSymbol (symbol);
            try
            {
                (decimal stepSize, decimal minQty) = await GetLotSizeAsync (sym);
                if (stepSize > 0)
                    quantity = Math.Floor (quantity / stepSize) * stepSize;
                if (quantity < minQty)
                    quantity = minQty;
                if (quantity <= 0)
                {
                    Log ($"PlaceLimitOrder SKIP {sym}: quantity=0 (stepSize={stepSize}, minQty={minQty})");
                    return null;
                }
                string query = $"symbol={sym}&side={side}&type=LIMIT&timeInForce=GTC&quantity={quantity.ToString (CultureInfo.InvariantCulture)}&price={price.ToString (CultureInfo.InvariantCulture)}&timestamp={GetTimestamp ()}";
                string signature = CreateSignature (query);
                var content = new StringContent ($"{query}&signature={signature}", Encoding.UTF8, "application/x-www-form-urlencoded");
                var request = new HttpRequestMessage (HttpMethod.Post, "/api/v3/order") { Content = content };
                var response = await SendWithRetryAsync (request);
                string body = await response.Content.ReadAsStringAsync ();
                if (response.IsSuccessStatusCode)
                {
                    return JObject.Parse (body);
                }
                Log ($"PlaceLimitOrder ERROR for {symbol}: {body}");
                return null;
            }
            catch (Exception ex)
            {
                Log ($"PlaceLimitOrder EXCEPTION: {ex.Message}");
                return null;
            }
        }

        public async Task<bool> CancelOrder(string symbol, long orderId)
        {
            string sym = NormalizeSymbol (symbol);
            try
            {
                long timestamp = GetTimestamp ();
                string query = $"symbol={sym}&orderId={orderId}&timestamp={timestamp}";
                string signature = CreateSignature (query);
                var request = new HttpRequestMessage (HttpMethod.Delete, MakeUri ($"/api/v3/order?{query}&signature={signature}"));
                var response = await SendWithRetryAsync (request);
                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                Log ($"CancelOrder exception: {ex.Message}");
                return false;
            }
        }

        /// <summary>Статус одного ордера (GET /api/v3/order): status, executedQty, cummulativeQuoteQty.</summary>
        public async Task<JObject> GetOrderAsync(string symbol, long orderId)
        {
            string sym = NormalizeSymbol (symbol);
            try
            {
                long timestamp = GetTimestamp ();
                string query = $"symbol={sym}&orderId={orderId}&timestamp={timestamp}";
                string signature = CreateSignature (query);
                var request = new HttpRequestMessage (HttpMethod.Get, MakeUri ($"/api/v3/order?{query}&signature={signature}"));
                var response = await SendWithRetryAsync (request);
                string body = await response.Content.ReadAsStringAsync ();
                if (response.IsSuccessStatusCode)
                {
                    return JObject.Parse (body);
                }
                Log ($"GetOrder error for {symbol} {orderId}: {body}");
                return null;
            }
            catch (Exception ex)
            {
                Log ($"GetOrder exception: {ex.Message}");
                return null;
            }
        }

        public async Task<decimal> GetPriceAsync(string symbol)
        {
            if (_priceCache.TryGetValue (symbol, out var cached) && DateTime.UtcNow < cached.Expiry)
            {
                return cached.Price;
            }
            try
            {
                var request = new HttpRequestMessage (HttpMethod.Get, $"/api/v3/ticker/price?symbol={symbol}");
                var response = await SendWithRetryAsync (request);
                if (response != null && response.IsSuccessStatusCode)
                {
                    string body = await response.Content.ReadAsStringAsync ();
                    var json = JObject.Parse (body);
                    decimal price = decimal.Parse (json["price"].ToString (), CultureInfo.InvariantCulture);
                    _priceCache[symbol] = (price, DateTime.UtcNow.AddSeconds (PriceCacheSeconds));
                    return price;
                }
                return 0;
            }
            catch
            {
                return 0;
            }
        }

        private string CreateSignature(string query)
        {
            using (var hmac = new HMACSHA256 (Encoding.UTF8.GetBytes (_apiSecret)))
            {
                return BitConverter.ToString (hmac.ComputeHash (Encoding.UTF8.GetBytes (query))).Replace ("-", "").ToLower ();
            }
        }

        public void Dispose()
        {
            _rateLimiter.Dispose ();
            _throttleLock.Dispose ();
            _syncLock.Dispose ();
            _exchangeInfoLock.Dispose ();
            _balanceLock.Dispose ();
            _dustLock.Dispose ();
            _requestQueueLock.Dispose ();
            _httpClient.Dispose ();
        }

        public async Task<string> GetServerInfo()
        {
            try
            {
                var response = await _httpClient.GetAsync ("/api/v3/ping");
                if (response.IsSuccessStatusCode)
                {
                    // Дополнительно проверяем время сервера
                    var timeResponse = await _httpClient.GetStringAsync ("/api/v3/time");
                    var timeJson = JObject.Parse (timeResponse);
                    long serverTime = timeJson["serverTime"].Value<long> ();
                    var localTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ();
                    var timeDiff = Math.Abs (serverTime - localTime);

                    return $"OK (разница времени: {timeDiff}мс)";
                }
                return $"Ошибка: {response.StatusCode}";
            }
            catch (Exception ex)
            {
                return $"Исключение: {ex.Message}";
            }
        }

        public async Task<List<BinanceKline>> GetKlinesAsync(string symbol, string interval, int limit = 500)
        {
            return await GetKlinesAsync (symbol, interval, limit, endTime: null);
        }

        public async Task<List<BinanceKline>> GetKlinesAsync(string symbol, string interval, int limit, DateTime? endTime)
        {
            var sw = Stopwatch.StartNew ();
            try
            {
                string cleanSymbol = symbol.Trim ().ToUpperInvariant ();
                string query = $"/api/v3/klines?symbol={cleanSymbol}&interval={interval}&limit={limit}";
                if (endTime.HasValue)
                {
                    long endMs = new DateTimeOffset (endTime.Value, TimeSpan.Zero).ToUnixTimeMilliseconds ();
                    query += $"&endTime={endMs}";
                }
                var requestUri = new Uri (_httpClient.BaseAddress, query);
                var request = new HttpRequestMessage (HttpMethod.Get, requestUri);
                var response = await SendWithRetryAsync (request);
                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync ();
                    var data = JArray.Parse (json);
                    return data.Select (item => new BinanceKline
                    {
                        Open = decimal.Parse (item[1].ToString (), CultureInfo.InvariantCulture),
                        High = decimal.Parse (item[2].ToString (), CultureInfo.InvariantCulture),
                        Low = decimal.Parse (item[3].ToString (), CultureInfo.InvariantCulture),
                        Close = decimal.Parse (item[4].ToString (), CultureInfo.InvariantCulture),
                        Volume = decimal.Parse (item[5].ToString (), CultureInfo.InvariantCulture),
                        OpenTime = DateTimeOffset.FromUnixTimeMilliseconds ((long)item[0]).DateTime
                    }).ToList ();
                }
                string errorBody = await response.Content.ReadAsStringAsync ();
                Log ($"❌ GetKlinesAsync {symbol}: HTTP {(int)response.StatusCode} — {errorBody}");
                return new List<BinanceKline> ();
            }
            catch (Exception ex)
            {
                Log ($"❌ GetKlinesAsync {symbol}: {ex.Message}");
                return new List<BinanceKline> ();
            }
            finally
            {
                sw.Stop ();
                if (sw.ElapsedMilliseconds > 500)
                    Log ($"⏱️ GetKlinesAsync {symbol} занял {sw.ElapsedMilliseconds} мс");
            }
        }

        public async Task<JObject> GetAccountInfoAsync()
        {
            try
            {
                long timestamp = GetTimestamp ();
                string query = $"timestamp={timestamp}";
                string signature = CreateSignature (query);
                var request = new HttpRequestMessage (HttpMethod.Get, MakeUri ($"/api/v3/account?{query}&signature={signature}"));
                request.Headers.Add ("X-MBX-APIKEY", _apiKey);

                var response = await SendWithRetryAsync (request);
                string body = await response.Content.ReadAsStringAsync ();

                if (response.IsSuccessStatusCode)
                {
                    return JObject.Parse (body);
                }

                string errorMsg = ParseBinanceError (body, response.StatusCode);
                Log ($"GetAccountInfoAsync ошибка: {response.StatusCode} - {errorMsg}");
                return null;
            }
            catch (Exception ex)
            {
                Log ($"GetAccountInfoAsync исключение: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Парсит ошибку Binance API и выдаёт человекочитаемое объяснение с советами.
        /// </summary>
        private string ParseBinanceError(string body, System.Net.HttpStatusCode statusCode)
        {
            try
            {
                var json = JObject.Parse (body);
                if (json.TryGetValue ("code", out var codeToken) && json.TryGetValue ("msg", out var msgToken))
                {
                    int code = (int)codeToken;
                    string msg = (string)msgToken;

                    switch (code)
                    {
                        case -2015:
                            return $"UNAUTHORIZED ({code}): {msg}\n" +
                                   "💡 Проверьте:\n" +
                                   "  • API Key указан правильно и не истёк\n" +
                                   "  • IP адрес разрешён в настройках API (IP Whitelist)\n" +
                                   "  • Подписи запросов генерируются корректно\n" +
                                   "  • Часовые ограничения (US market hours, если торгуете акциями)";

                        case -2010:
                            return $"INSUFFICIENT BALANCE ({code}): {msg}";

                        case -1013:
                            return $"INVALID QUANTITY ({code}): {msg}\n💡 Количество не соответствует LOT_SIZE фильтру";

                        case -2016:
                            return $"NO TRADING WINDOW ({code}): {msg}\n💡 Рынок закрыт или есть ограничения на торговлю";

                        default:
                            return $"Binance API Error ({code}): {msg}";
                    }
                }
            }
            catch
            {
                // Если парсинг JSON упал, просто вернём сырой body
            }

            return $"HTTP {statusCode}: {body}";
        }

        public async Task<decimal> GetAccountBalanceAsync(string asset)
        {
            if (asset == "USDC")
            {
                lock (_balanceLock)
                {
                    if (_cachedBalance > 0 && DateTime.UtcNow < _balanceCacheExpiry)
                        return _cachedBalance;
                }
            }
            try
            {
                var accountInfo = await GetAccountInfoAsync ();
                if (accountInfo != null && accountInfo["balances"] != null)
                {
                    foreach (var balance in accountInfo["balances"])
                    {
                        string assetStr = balance["asset"]?.ToString ();
                        if (assetStr == asset)
                        {
                            if (decimal.TryParse (balance["free"]?.ToString (), NumberStyles.Any, CultureInfo.InvariantCulture, out decimal free))
                            {
                                if (asset == "USDC")
                                {
                                    lock (_balanceLock)
                                    {
                                        _cachedBalance = free;
                                        _balanceCacheExpiry = DateTime.UtcNow.AddSeconds (BalanceCacheSeconds);
                                    }
                                }
                                return free;
                            }
                        }
                    }
                }
                return 0;
            }
            catch (Exception ex)
            {
                Log ($"GetAccountBalanceAsync ошибка: {ex.Message}");
                return 0;
            }
        }

        /// <summary>
        /// Получает список активов в гибком Earn (Simple Earn Flexible) с поддержкой пагинации.
        /// </summary>
        public async Task<JArray> GetFlexibleEarnBalanceAsync()
        {
            try
            {
                var allRows = new JArray ();
                int currentPage = 1;
                int size = 100;
                int maxPages = 50;
                bool hasMore = true;

                while (hasMore)
                {
                    long timestamp = GetTimestamp ();
                    int recvWindow = 5000;
                    string query = $"timestamp={timestamp}&recvWindow={recvWindow}&size={size}&current={currentPage}";
                    string signature = CreateSignature (query);

                    var request = new HttpRequestMessage (HttpMethod.Get, MakeUri ($"/sapi/v1/simple-earn/flexible/position?{query}&signature={signature}"));
                    request.Headers.Add ("X-MBX-APIKEY", _apiKey);

                    var response = await SendWithRetryAsync (request);
                    string jsonString = await response.Content.ReadAsStringAsync ();

                    if (!response.IsSuccessStatusCode)
                    {
                        Log ($"GetFlexibleEarnBalanceAsync error: {TruncateLog (jsonString)}");
                        break;
                    }

                    JToken token = JToken.Parse (jsonString);
                    JArray rows = null;
                    int total = 0;

                    if (token is JArray array)
                    {
                        rows = array;
                        total = rows.Count;
                        hasMore = false; // Если пришёл массив, то это все данные
                    }
                    else if (token is JObject obj)
                    {
                        if (obj["rows"] != null)
                        {
                            rows = (JArray)obj["rows"];
                            total = obj["total"]?.Value<int> () ?? 0;
                            hasMore = currentPage * size < total;
                        }
                        else if (obj["list"] != null)
                        {
                            rows = (JArray)obj["list"];
                            total = obj["total"]?.Value<int> () ?? 0;
                            hasMore = currentPage * size < total;
                        }
                    }

                    if (rows != null && rows.Count > 0)
                    {
                        foreach (var item in rows)
                        {
                            allRows.Add (item);
                        }
                    }

                    currentPage++;

                    if (hasMore && currentPage > maxPages)
                    {
                        Log ($"⚠️ GetFlexibleEarnBalanceAsync: превышен лимит страниц ({maxPages})");
                        break;
                    }

                    if (hasMore)
                    {
                        await Task.Delay (200); // Небольшая задержка между запросами
                    }
                }

                return allRows;
            }
            catch (Exception ex)
            {
                Log ($"Exception GetFlexibleEarn: {ex.Message}");
                return new JArray ();
            }
        }

        public async Task<List<string>> GetTopVolumePairsAsync(string quoteAsset = "USDC", int topCount = 20)
        {
            try
            {
                var request = new HttpRequestMessage (HttpMethod.Get, "/api/v3/ticker/24hr");
                var response = await SendWithRetryAsync (request);
                if (!response.IsSuccessStatusCode)
                    return new List<string> ();
                var json = await response.Content.ReadAsStringAsync ();
                var tickers = JArray.Parse (json);
                var filtered = tickers
                    .Where (t => t["symbol"].ToString ().EndsWith (quoteAsset, StringComparison.Ordinal))
                    .Select (t => new
                    {
                        Symbol = t["symbol"].ToString (),
                        Volume = decimal.Parse (t["quoteVolume"].ToString (), CultureInfo.InvariantCulture)
                    })
                    .OrderByDescending (x => x.Volume)
                    .Take (topCount)
                    .Select (x => x.Symbol)
                    .ToList ();
                return filtered;
            }
            catch (Exception ex)
            {
                Log ($"GetTopVolumePairsAsync error: {ex.Message}");
                return new List<string> { "BTCUSDC", "ETHUSDC", "SOLUSDC", "XRPUSDC" };
            }
        }

        public async Task<decimal> GetStepSizeAsync(string symbol)
        {
            if (_stepSizeCache.TryGetValue (symbol, out var cached))
                return cached;

            var exchangeInfo = await GetExchangeInfoAsync ();
            var symInfo = exchangeInfo["symbols"]?.FirstOrDefault (s => s["symbol"]?.ToString ().Trim () == symbol);
            if (symInfo == null)
            {
                Log ($"⚠️ GetStepSizeAsync: символ {symbol} не найден в exchangeInfo (всего {exchangeInfo["symbols"]?.Count () ?? 0}), используется fallback stepSize=1");
                _stepSizeCache[symbol] = 1m;
                return 1m;
            }
            var lotSize = symInfo?["filters"]?.FirstOrDefault (f => f["filterType"]?.ToString () == "LOT_SIZE");
            if (lotSize != null && lotSize["stepSize"] != null)
            {
                decimal step = decimal.Parse (lotSize["stepSize"].ToString (), CultureInfo.InvariantCulture);
                _stepSizeCache[symbol] = step;
                return step;
            }
            Log ($"⚠️ GetStepSizeAsync: LOT_SIZE фильтр не найден для {symbol}, используется fallback stepSize=1");
            _stepSizeCache[symbol] = 1m;
            return 1m;
        }

        /// <summary>
        /// Возвращает (stepSize, minQty) для символа из LOT_SIZE фильтра.
        /// stepSize — шаг округления количества; minQty — минимальное количество для ордера.
        /// </summary>
        public async Task<(decimal stepSize, decimal minQty)> GetLotSizeAsync(string symbol)
        {
            var exchangeInfo = await GetExchangeInfoAsync ();
            var symInfo = exchangeInfo["symbols"]?.FirstOrDefault (s => s["symbol"]?.ToString ().Trim () == symbol);
            if (symInfo == null)
            {
                Log ($"⚠️ GetLotSizeAsync: символ {symbol} не найден в exchangeInfo, используется fallback stepSize=1");
                return (1m, 0m);
            }
            var lotSize = symInfo?["filters"]?.FirstOrDefault (f => f["filterType"]?.ToString () == "LOT_SIZE");
            if (lotSize != null)
            {
                decimal step = lotSize["stepSize"] != null
                    ? decimal.Parse (lotSize["stepSize"].ToString (), CultureInfo.InvariantCulture) : 1m;
                decimal minQ = lotSize["minQty"] != null
                    ? decimal.Parse (lotSize["minQty"].ToString (), CultureInfo.InvariantCulture) : 0m;
                if (!_stepSizeCache.ContainsKey (symbol)) _stepSizeCache[symbol] = step;
                return (step, minQ);
            }
            Log ($"⚠️ GetLotSizeAsync: LOT_SIZE фильтр не найден для {symbol}, используется fallback stepSize=1");
            return (1m, 0m);
        }

        /// <summary>
        /// Возвращает MIN_NOTIONAL для символа из NOTIONAL фильтра.
        /// По умолчанию 5 USDC для большинства пар, 1 USDC для DOGE/WIF/BOME, ~100 для BTC.
        /// </summary>
        public async Task<decimal> GetMinNotionalAsync(string symbol)
        {
            if (_minNotionalCache.TryGetValue (symbol, out decimal cached))
                return cached;

            var exchangeInfo = await GetExchangeInfoAsync ();
            var symInfo = exchangeInfo["symbols"]?.FirstOrDefault (s => s["symbol"]?.ToString ().Trim () == symbol);
            var notionalFilter = symInfo?["filters"]?.FirstOrDefault (
                f => f["filterType"]?.ToString () == "NOTIONAL" || f["filterType"]?.ToString () == "MIN_NOTIONAL");

            decimal minNotional = 5m; // Default for USDC pairs
            if (notionalFilter != null)
            {
                if (notionalFilter["minNotional"] != null)
                    minNotional = decimal.Parse (notionalFilter["minNotional"].ToString (), CultureInfo.InvariantCulture);
                else if (notionalFilter["notional"] != null)
                    minNotional = decimal.Parse (notionalFilter["notional"].ToString (), CultureInfo.InvariantCulture);
            }

            _minNotionalCache[symbol] = minNotional;
            return minNotional;
        }

        /// <summary>
        /// Получить все пары с их minNotional из exchangeInfo (один запрос).
        /// Возвращает словарь symbol → minNotional.
        /// </summary>
        public async Task<Dictionary<string, decimal>> GetAllMinNotionalsAsync()
        {
            var result = new Dictionary<string, decimal> ();
            var exchangeInfo = await GetExchangeInfoAsync ();
            var symbols = exchangeInfo["symbols"];
            if (symbols == null) return result;

            foreach (var sym in symbols)
            {
                string symbol = sym["symbol"]?.ToString () ?? "";
                var filters = sym["filters"];
                if (filters == null) continue;

                var notionalFilter = filters.FirstOrDefault (
                    f => f["filterType"]?.ToString () == "NOTIONAL" || f["filterType"]?.ToString () == "MIN_NOTIONAL");

                decimal minNotional = 5m;
                if (notionalFilter != null)
                {
                    if (notionalFilter["minNotional"] != null)
                        minNotional = decimal.Parse (notionalFilter["minNotional"].ToString (), CultureInfo.InvariantCulture);
                    else if (notionalFilter["notional"] != null)
                        minNotional = decimal.Parse (notionalFilter["notional"].ToString (), CultureInfo.InvariantCulture);
                }

                result[symbol] = minNotional;
                _minNotionalCache[symbol] = minNotional;
            }
            return result;
        }

        public async Task<decimal> GetTickSizeAsync(string symbol)
        {
            var exchangeInfo = await GetExchangeInfoAsync ();
            var symInfo = exchangeInfo["symbols"]?.FirstOrDefault (s => s["symbol"]?.ToString ().Trim () == symbol);
            var priceFilter = symInfo?["filters"]?.FirstOrDefault (f => f["filterType"]?.ToString () == "PRICE_FILTER");
            if (priceFilter != null && priceFilter["tickSize"] != null)
            {
                return decimal.Parse (priceFilter["tickSize"].ToString (), CultureInfo.InvariantCulture);
            }
            return 0.0001m;
        }

        public async Task<decimal> GetATRAsync(string symbol, int period = 14, string interval = "1h")
        {
            try
            {
                var klines = await GetKlinesAsync (symbol, interval, period + 1);
                if (klines == null || klines.Count < period) return 0;
                decimal atr = 0;
                for (int i = 1; i <= period; i++)
                {
                    decimal tr = Math.Max (klines[i].High - klines[i].Low,
                        Math.Max (Math.Abs (klines[i].High - klines[i - 1].Close),
                                 Math.Abs (klines[i].Low - klines[i - 1].Close)));
                    atr += tr;
                }
                return atr / period;
            }
            catch (Exception ex)
            {
                Log ($"GetATRAsync error: {ex.Message}");
                return 0;
            }
        }

        private async Task<JObject> GetExchangeInfoAsync()
        {
            if (_exchangeInfo != null && DateTime.UtcNow < _exchangeInfoExpiry) return _exchangeInfo;
            await _exchangeInfoLock.WaitAsync ();
            try
            {
                if (_exchangeInfo != null && DateTime.UtcNow < _exchangeInfoExpiry) return _exchangeInfo;
                var response = await _httpClient.GetAsync ("/api/v3/exchangeInfo");
                if (response.IsSuccessStatusCode)
                {
                    string json = await response.Content.ReadAsStringAsync ();
                    _exchangeInfo = JObject.Parse (json);
                    _exchangeInfoExpiry = DateTime.UtcNow.AddHours (24);
                    var symbols = _exchangeInfo["symbols"];
                    Log ($"📊 Spot exchangeInfo: {symbols?.Count () ?? 0} символов загружено");
                    return _exchangeInfo;
                }
                Log ($"⚠️ Spot exchangeInfo: HTTP {(int)response.StatusCode} — используется пустой JObject");
                return new JObject ();
            }
            finally { _exchangeInfoLock.Release (); }
        }

        public async Task<JArray> GetFlexibleProductsAsync(string asset)
        {
            try
            {
                long timestamp = GetTimestamp ();
                int recvWindow = 5000;
                string query = $"asset={asset}&timestamp={timestamp}&recvWindow={recvWindow}";
                string signature = CreateSignature (query);

                var request = new HttpRequestMessage (HttpMethod.Get, MakeUri ($"/sapi/v1/simple-earn/flexible/list?{query}&signature={signature}"));
                request.Headers.Add ("X-MBX-APIKEY", _apiKey);

                var response = await SendWithRetryAsync (request);
                string json = await response.Content.ReadAsStringAsync ();

                if (response.IsSuccessStatusCode)
                {
                    var result = JObject.Parse (json);
                    return result["rows"] as JArray ?? new JArray ();
                }
                Log ($"GetFlexibleProducts error: {TruncateLog (json)}");
            }
            catch (Exception ex) { Log ($"GetFlexibleProducts exception: {ex.Message}"); }
            return new JArray ();
        }

        public async Task<bool> SubscribeFlexibleEarnAsync(string productId, decimal amount)
        {
            try
            {
                long timestamp = GetTimestamp ();
                int recvWindow = 5000;
                string query = $"productId={productId}&amount={amount.ToString (CultureInfo.InvariantCulture)}&timestamp={timestamp}&recvWindow={recvWindow}";
                string signature = CreateSignature (query);

                var content = new StringContent ($"{query}&signature={signature}", Encoding.UTF8, "application/x-www-form-urlencoded");
                var request = new HttpRequestMessage (HttpMethod.Post, "/sapi/v1/simple-earn/flexible/subscribe") { Content = content };
                request.Headers.Add ("X-MBX-APIKEY", _apiKey);

                var response = await SendWithRetryAsync (request);
                string json = await response.Content.ReadAsStringAsync ();

                if (response.IsSuccessStatusCode)
                    return true;

                Log ($"Subscribe error: {TruncateLog (json)}");
            }
            catch (Exception ex) { Log ($"Subscribe exception: {ex.Message}"); }
            return false;
        }

        /// <summary>
        /// Умное ограничение частоты запросов
        /// </summary>
        private async Task ThrottleAsync(int estimatedWeight = 1)
        {
            await _throttleLock.WaitAsync ();
            try
            {
                var now = DateTime.UtcNow;

                // Сброс веса каждую минуту
                if (now - _weightResetTime > TimeSpan.FromMinutes (1))
                {
                    _currentWeight = 0;
                    _weightResetTime = now;
                }

                // Проверка лимита веса
                if (_currentWeight + estimatedWeight > _maxWeightPerMinute)
                {
                    int waitMs = (int)( _weightResetTime.AddMinutes (1) - now ).TotalMilliseconds + 100;
                    System.Diagnostics.Debug.WriteLine ($"⏳ Rate limit: ждём {waitMs}мс (вес {_currentWeight}/{_maxWeightPerMinute})");
                    DateTime resetTimeBeforeWait = _weightResetTime;
                    _throttleLock.Release ();
                    await Task.Delay (Math.Max (100, waitMs));
                    await _throttleLock.WaitAsync ();
                    // Only reset if no other thread already did it
                    if (_weightResetTime == resetTimeBeforeWait)
                    {
                        _currentWeight = 0;
                        _weightResetTime = DateTime.UtcNow;
                    }
                }

                // Очистка старых записей
                while (_requestTimes.Count > 0 && _requestTimes.Peek () < now.AddSeconds (-1))
                    _requestTimes.Dequeue ();

                // Проверка лимита запросов в секунду
                if (_requestTimes.Count >= _maxRequestsPerSecond)
                {
                    int delayMs = 1000 - (int)( now - _requestTimes.Peek () ).TotalMilliseconds;
                    if (delayMs > 0 && delayMs < 5000)
                    {
                        System.Diagnostics.Debug.WriteLine ($"⏳ Throttle: ждём {delayMs}мс (запросов {_requestTimes.Count}/{_maxRequestsPerSecond})");
                        _throttleLock.Release ();
                        await Task.Delay (delayMs);
                        await _throttleLock.WaitAsync ();
                    }
                }

                _requestTimes.Enqueue (DateTime.UtcNow);
                _currentWeight += estimatedWeight;
            }
            finally
            {
                _throttleLock.Release ();
            }

            await _rateLimiter.WaitAsync ();
            try
            {
                await Task.Delay (50);
            }
            finally
            {
                _rateLimiter.Release ();
            }
        }

        // Обёртка для API методов с учётом веса:
        private async Task<HttpResponseMessage> SendWithRetryAndThrottleAsync(HttpRequestMessage request, int estimatedWeight = 1)
        {
            await ThrottleAsync (estimatedWeight);
            return await SendWithRetryAsync (request);
        }
    }
}