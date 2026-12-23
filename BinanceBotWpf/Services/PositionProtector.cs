using BinanceBotWpf.Models;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace BinanceBotWpf.Services
{
    /// <summary>
    /// Защита открытых позиций: трейлинг-стоп, частичная фиксация, таймауты
    /// </summary>
    public class PositionProtector : IPositionProtector
    {
        private readonly BinanceClient _client;
        private readonly PositionManager _positionManager;
        private readonly Action<string> _logger;
        private WebSocketPriceManager _wsManager;
        private Action<TradeLog> _tradeRecorder;

        public bool EnableDynamicTrailingStop { get; set; } = true;
        public decimal ActivationProfitPercent { get; set; } = 0.02m; // Активация при +2%
        public decimal TrailingStepPercent { get; set; } = 0.005m;    // Шаг трейлинга 0.5%
        private readonly ConcurrentDictionary<string, decimal> _lastTrailingPrice = new ();
        private readonly PositionLoopGuard _loopGuard = new ();

        public decimal TrailingStopPercent { get; set; } = 0.02m;
        public decimal PartialClosePercent { get; set; } = 0.05m; // 5% профита -> частичная фиксация
        public TimeSpan MaxHoldTime { get; set; } = TimeSpan.FromHours (2);
        public decimal PartialCloseQtyPercent { get; set; } = 0.5m; // Закрываем 50% при частичной фиксации

        public PositionProtector(BinanceClient client, PositionManager positionManager, Action<string> logger)
        {
            _client = client;
            _positionManager = positionManager;
            _logger = logger;
        }

        /// <summary>
        /// Установить менеджер WebSocket для проверки актуальности цен.
        /// Если цена для символа протухла (> MaxPriceAgeSeconds), защитные действия пропускаются.
        /// </summary>
        public void SetWebSocketManager(WebSocketPriceManager wsManager)
        {
            _wsManager = wsManager;
        }

        public void SetTradeRecorder(Action<TradeLog> recorder)
        {
            _tradeRecorder = recorder;
        }

        // Публичный метод для установки логгера
        public void SetLogger(Action<string> logger)
        {
            // Поле _logger только для чтения, нельзя изменить после конструктора
            // Этот метод оставлен для совместимости, но ничего не делает
        }

        /// <summary>
        /// Проверка и обновление всех защит
        /// </summary>
        public async Task<List<(string Symbol, string Reason)>> CheckAndProtectAsync(Func<string, decimal> getCurrentPrice, Func<string, Task<decimal>> restPriceFetcher = null)
        {
            var toClose = new List<(string Symbol, string Reason)> ();

            foreach (var sym in _positionManager.GetSymbols ())
            {
                if (!_positionManager.TryGet (sym, out var pos)) continue;

                decimal price = getCurrentPrice (sym);

                // Если цена протухла — пробуем подтянуть через REST API
                if (_wsManager != null && !_wsManager.IsPriceFresh (sym) && restPriceFetcher != null)
                {
                    try
                    {
                        decimal restPrice = await restPriceFetcher (sym);
                        if (restPrice > 0)
                        {
                            price = restPrice;
                            _wsManager?.UpdatePrice (sym, restPrice);
                            _logger?.Invoke ($"🔄 {sym}: цена обновлена через REST ({restPrice:F6})");
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger?.Invoke ($"⚠️ {sym}: REST-фолбэк цены не удался ({ex.Message}), используем кэш");
                    }
                }

                if (price <= 0) continue;

                // Фантомная позиция: актива на бирже уже нет (продан вручную
                // или ордер исполнился вне бота), а учёт остался. Без снятия
                // такой позиции цикл закрытия повторяется каждые 10 секунд.
                if (pos.IsUnprotected || price <= pos.StopLossPrice || price >= pos.TakeProfitPrice)
                {
                    decimal? totalBalance = await GetTotalAssetBalanceAsync (sym);
                    if (totalBalance.HasValue && _loopGuard.RegisterBalanceObservation (sym, totalBalance.Value, pos.Quantity))
                    {
                        _logger?.Invoke ($"🧹 {sym}: суммарный баланс актива {totalBalance.Value:F8} при позиции {pos.Quantity:F8} уже {PositionLoopGuard.PhantomObservationsRequired} проверки подряд — позиция фантомная, снимаю из учёта");
                        _positionManager.Remove (sym);
                        await _positionManager.SaveAsync ();
                        _loopGuard.Forget (sym);
                        _lastTrailingPrice.TryRemove (sym, out _);
                        continue;
                    }
                }

                // Если позиция осталась без OCO-защиты на бирже после прошлого сбоя — пробуем восстановить в первую очередь
                if (pos.IsUnprotected)
                {
                    _logger?.Invoke ($"🔁 Повторная попытка восстановить защиту для {sym} (позиция без OCO на бирже)");
                    await UpdateOcoOrder (sym, pos);
                }

                // Динамический трейлинг-стоп (может сделать частичную фиксацию 25%)
                bool dynamicPartialClosed = await UpdateDynamicTrailingStopAsync (sym, pos, price);

                // Стандартный трейлинг-стоп
                await UpdateTrailingStopAsync (sym, pos, price);

                // Частичная фиксация — только если динамический трейлинг уже не закрывал в этом цикле
                if (!dynamicPartialClosed)
                    await CheckPartialCloseAsync (sym, pos, price);

                // Проверка условий закрытия
                string closeReason = GetCloseReason (pos, price);
                if (closeReason != null && _loopGuard.TryRegisterCloseAttempt (sym, DateTime.UtcNow))
                {
                    toClose.Add ((sym, closeReason));
                    _lastTrailingPrice.TryRemove (sym, out _);
                }
            }

            return toClose;
        }

        /// <summary>
        /// Суммарный баланс базового актива: free + locked на споте плюс Earn.
        /// Null, если биржа не ответила: по отсутствию ответа фантом не определяем.
        /// </summary>
        private async Task<decimal?> GetTotalAssetBalanceAsync(string symbol)
        {
            try
            {
                string baseAsset = symbol.Replace ("USDC", "").Replace ("USDT", "");
                JObject account = await _client.GetAccountInfoAsync ();
                if (account?["balances"] == null) return null;

                decimal total = 0;
                foreach (JToken balance in account["balances"])
                {
                    if (balance["asset"]?.ToString () != baseAsset) continue;
                    total += decimal.Parse (balance["free"]?.ToString () ?? "0", CultureInfo.InvariantCulture);
                    total += decimal.Parse (balance["locked"]?.ToString () ?? "0", CultureInfo.InvariantCulture);
                }

                JArray earnPositions = await _client.GetFlexibleEarnBalanceAsync ();
                if (earnPositions != null)
                {
                    foreach (JToken item in earnPositions)
                    {
                        if (item["asset"]?.ToString () != baseAsset) continue;
                        total += decimal.Parse (item["totalAmount"]?.ToString () ?? "0", CultureInfo.InvariantCulture);
                    }
                }

                return total;
            }
            catch (Exception ex)
            {
                _logger?.Invoke ($"⚠️ {symbol}: не удалось сверить суммарный баланс актива ({ex.Message})");
                return null;
            }
        }

        private async Task UpdateTrailingStopAsync(string symbol, OpenPosition pos, decimal currentPrice)
        {
            bool changed = false;

            // Обновляем максимальную цену
            if (currentPrice > pos.HighestPriceSinceOpen)
            {
                pos.HighestPriceSinceOpen = currentPrice;

                // Расчёт нового трейлинг-стопа
                decimal newStopLoss = pos.HighestPriceSinceOpen * ( 1 - TrailingStopPercent );

                if (newStopLoss > pos.StopLossPrice)
                {
                    pos.StopLossPrice = newStopLoss;
                    changed = true;
                    _logger?.Invoke ($"📈 Трейлинг-стоп {symbol}: SL повышен до {newStopLoss:F4}");

                    // Обновляем OCO ордер
                    await UpdateOcoOrder (symbol, pos);
                }
            }

            // Трейлинг тейк-профит (при росте)
            if (currentPrice > pos.HighestPrice)
            {
                pos.HighestPrice = currentPrice;
                decimal newTakeProfit = currentPrice * ( 1 + TrailingStopPercent );
                if (newTakeProfit > pos.TakeProfitPrice)
                {
                    pos.TakeProfitPrice = newTakeProfit;
                    changed = true;
                    _logger?.Invoke ($"📈 Трейлинг TP {symbol}: повышен до {newTakeProfit:F4}");
                    await UpdateOcoOrder (symbol, pos);
                }
            }

            if (changed)
                await _positionManager.SaveAsync ();
        }

        private async Task CheckPartialCloseAsync(string symbol, OpenPosition pos, decimal currentPrice)
        {
            if (pos.PartialClosed) return;

            decimal profitPercent = ( currentPrice - pos.EntryPrice ) / pos.EntryPrice;

            if (profitPercent >= PartialClosePercent && pos.Quantity > 0)
            {
                string asset = symbol.Replace ("USDC", "").Replace ("USDT", "");
                decimal spotBalance = await _client.GetAccountBalanceAsync (asset);
                if (spotBalance < 0.000001m)
                {
                    _logger?.Invoke ($"⚠️ Частичная фиксация {symbol} пропущена: нет {asset} на споте ({spotBalance})");
                    return;
                }

                decimal stepSize = await _client.GetStepSizeAsync (symbol);
                decimal closeQty = Math.Floor (pos.Quantity * PartialCloseQtyPercent / stepSize) * stepSize;
                closeQty = Math.Min (closeQty, spotBalance);
                closeQty = Math.Floor (closeQty / stepSize) * stepSize;

                if (closeQty > 0.000001m && closeQty < pos.Quantity)
                {
                    var order = await _client.PlaceOrder (symbol, "SELL", "MARKET", closeQty);
                    if (order != null)
                    {
                        decimal fee = TradeCosts.Fees (pos.EntryPrice, currentPrice, closeQty);
                        decimal pnl = TradeCosts.NetPnL (pos.EntryPrice, currentPrice, closeQty);
                        decimal pnlPct = TradeCosts.NetPnLPercent (pos.EntryPrice, currentPrice, closeQty);
                        _logger?.Invoke ($"🎯 Частичная фиксация {symbol}: продано {closeQty} по {currentPrice:F4}, PnL {pnl:F2} (комиссия {fee:F2})");

                        _tradeRecorder?.Invoke (new TradeLog
                        {
                            Symbol = symbol,
                            EntryPrice = pos.EntryPrice,
                            ExitPrice = currentPrice,
                            Quantity = closeQty,
                            IsLong = true,
                            PnL = pnl,
                            PnLPercent = pnlPct,
                            OpenTime = pos.OpenTime,
                            CloseTime = DateTime.UtcNow,
                            Reason = "Частичная фиксация",
                            Duration = DateTime.UtcNow - pos.OpenTime,
                            Action = "PARTIAL_CLOSE"
                        });

                        pos.Quantity -= closeQty;
                        pos.PartialClosed = true;

                        if (pos.Quantity <= 0.000001m)
                        {
                            _positionManager.Remove (symbol);
                        }
                        else
                        {
                            // Перемещаем стоп-лосс в безубыток
                            pos.StopLossPrice = pos.EntryPrice;
                            _logger?.Invoke ($"🛡️ Стоп-лосс {symbol} перемещён в безубыток: {pos.StopLossPrice:F4}");
                            await UpdateOcoOrder (symbol, pos);
                        }

                        await _positionManager.SaveAsync ();
                    }
                }
            }
        }

        private string GetCloseReason(OpenPosition pos, decimal currentPrice)
        {
            if (currentPrice <= pos.StopLossPrice)
            {
                _logger?.Invoke ($"🔴 Закрытие по стоп-лоссу: {pos.Symbol} {currentPrice:F4} <= {pos.StopLossPrice:F4}");
                return "Stop Loss";
            }

            if (currentPrice >= pos.TakeProfitPrice)
            {
                _logger?.Invoke ($"🟢 Закрытие по тейк-профиту: {pos.Symbol} {currentPrice:F4} >= {pos.TakeProfitPrice:F4}");
                return "Take Profit";
            }

            if (DateTime.UtcNow - pos.OpenTime > MaxHoldTime)
            {
                _logger?.Invoke ($"⏰ Закрытие по таймауту: {pos.Symbol} удержание {DateTime.UtcNow - pos.OpenTime}");
                return "Max Hold Time";
            }

            return null;
        }

        // ✅ Счётчики ошибок добавлены как поля класса:
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _ocoFailCount = new ();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _ocoNextRetry = new ();

        private async Task UpdateOcoOrder(string symbol, OpenPosition pos)
        {
            // ✅ Кулдаун: пропускаем если ещё не время
            if (_ocoNextRetry.TryGetValue (symbol, out var nextRetry) && DateTime.UtcNow < nextRetry)
            {
                _logger?.Invoke ($"⏳ {symbol}: OCO в кулдауне, следующая попытка в {nextRetry:HH:mm:ss}");
                return;
            }

            try
            {
                if (pos.OcoOrderListId != 0)
                {
                    bool cancelled = await _client.CancelOcoOrder (symbol, pos.OcoOrderListId);
                    if (!cancelled)
                        _logger?.Invoke ($"⚠️ Не удалось отменить старый OCO {pos.OcoOrderListId} для {symbol}");
                    pos.OcoOrderListId = 0;
                }

                // ✅ Проверяем реальный свободный баланс АКТИВА (не USDC!)
                string baseAsset = symbol.Replace ("USDC", "").Replace ("USDT", "");
                decimal freeAsset = await _client.GetAccountBalanceAsync (baseAsset);

                if (freeAsset < pos.Quantity * 0.99m)
                {
                    _logger?.Invoke ($"⚠️ {symbol}: Баланс {baseAsset}={freeAsset:F6} < нужного {pos.Quantity:F6}." +
                                    $" Актив ещё заблокирован в ордере. OCO отложен.");
                    pos.IsUnprotected = true;
                    return;
                }

                // ✅ Exponential Backoff: 3 попытки (2с, 4с)
                _ocoFailCount.TryGetValue (symbol, out int failCount);

                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    var newOco = await _client.PlaceOcoOrder (
                        symbol, pos.Quantity, pos.StopLossPrice, pos.TakeProfitPrice);

                    if (newOco != null)
                    {
                        pos.OcoOrderListId = (long)newOco["orderListId"];
                        pos.IsUnprotected = false;
                        _ocoFailCount[symbol] = 0;   // ✅ Сброс счётчика при успехе
                        _ocoNextRetry.TryRemove (symbol, out _);
                        _logger?.Invoke ($"✅ OCO ордер {symbol}: SL={pos.StopLossPrice:F4}, TP={pos.TakeProfitPrice:F4}");
                        return;
                    }

                    // Проверяем конкретную ошибку баланса — нет смысла retry
                    string lastErr = _client.LastOrderError ?? "";
                    if (lastErr.Contains ("-2010") || lastErr.Contains ("insufficient balance"))
                    {
                        _ocoFailCount[symbol] = 0;
                        _ocoNextRetry[symbol] = DateTime.UtcNow.AddMinutes (30);
                        pos.IsUnprotected = true;
                        _logger?.Invoke ($"🚫 {symbol}: OCO — недостаточно баланса ({pos.Quantity:F6} {baseAsset}). Повтор через 30 мин.");
                        return;
                    }

                    if (attempt < 3)
                    {
                        int delaySec = (int)Math.Pow (2, attempt); // 2с, 4с
                        _logger?.Invoke ($"⚠️ {symbol}: Попытка OCO {attempt}/3 не удалась, повтор через {delaySec}с...");
                        await Task.Delay (delaySec * 1000);
                    }
                }

                // ✅ Кулдаун: после 3 неудач ждём 2..10 минут
                _ocoFailCount[symbol] = ++failCount;
                int cooldownMin = Math.Min (failCount * 2, 10);
                _ocoNextRetry[symbol] = DateTime.UtcNow.AddMinutes (cooldownMin);

                pos.IsUnprotected = true;
                _logger?.Invoke ($"🚨 {symbol}: OCO провалился 3/3. Следующая попытка через {cooldownMin}мин.");
            }
            catch (Exception ex)
            {
                pos.OcoOrderListId = 0;
                pos.IsUnprotected = true;
                _logger?.Invoke ($"⚠️ Исключение OCO {symbol}: {ex.Message}");
            }
        }

        /// <summary>
        /// Динамический трейлинг-стоп (может как повышать, так и понижать SL)
        /// </summary>
        private async Task<bool> UpdateDynamicTrailingStopAsync(string symbol, OpenPosition pos, decimal currentPrice)
        {
            if (!EnableDynamicTrailingStop) return false;

            decimal profitPercent = ( currentPrice - pos.EntryPrice ) / pos.EntryPrice;

            // Активация только после достижения порога прибыли
            if (profitPercent < ActivationProfitPercent) return false;

            // Получаем последнюю зафиксированную цену
            if (!_lastTrailingPrice.TryGetValue (symbol, out decimal lastPrice))
                lastPrice = pos.EntryPrice;

            // Проверяем, нужно ли обновить трейлинг-стоп
            decimal priceIncrease = ( currentPrice - lastPrice ) / lastPrice;

            if (priceIncrease >= TrailingStepPercent)
            {
                // Цена выросла на шаг трейлинга -> повышаем стоп-лосс
                decimal newStopLoss = currentPrice * ( 1 - TrailingStopPercent );

                if (newStopLoss > pos.StopLossPrice)
                {
                    pos.StopLossPrice = newStopLoss;
                    _lastTrailingPrice[symbol] = currentPrice;

                    _logger?.Invoke ($"📈 Динамический трейлинг {symbol}: SL повышен до {newStopLoss:F4} (прибыль {profitPercent:P1})");
                    await UpdateOcoOrder (symbol, pos);
                }
            }
            else if (priceIncrease < -TrailingStepPercent)
            {
                // Цена упала на шаг трейлинга -> фиксируем часть прибыли
                string asset = symbol.Replace ("USDC", "").Replace ("USDT", "");
                decimal spotBalance = await _client.GetAccountBalanceAsync (asset);
                if (spotBalance < 0.000001m)
                {
                    _logger?.Invoke ($"⚠️ Динамический трейлинг {symbol} пропущен: нет {asset} на споте ({spotBalance})");
                    return false;
                }

                decimal partialQty = pos.Quantity * 0.25m;
                decimal stepSize = await _client.GetStepSizeAsync (symbol);
                decimal closeQty = Math.Floor (partialQty / stepSize) * stepSize;
                closeQty = Math.Min (closeQty, spotBalance);
                closeQty = Math.Floor (closeQty / stepSize) * stepSize;

                if (closeQty > 0.000001m && closeQty < pos.Quantity)
                {
                    var order = await _client.PlaceOrder (symbol, "SELL", "MARKET", closeQty);
                    if (order != null)
                    {
                        decimal pnl = ( currentPrice - pos.EntryPrice ) * closeQty;
                        _logger?.Invoke ($"🎯 Динамический трейлинг {symbol}: продано {closeQty} по {currentPrice:F4}, PnL {pnl:F2}");

                        pos.Quantity -= closeQty;
                        pos.PartialClosed = true;
                        _lastTrailingPrice[symbol] = currentPrice;

                        if (pos.Quantity <= 0.000001m)
                        {
                            _positionManager.Remove (symbol);
                        }
                        await _positionManager.SaveAsync ();
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Отправка трейлинг-стопа на фьючерсах через API (TRAILING_STOP_MARKET)
        /// </summary>
        public async Task UpdateTrailingStopAsync(BinanceFuturesClient futuresClient, string symbol, decimal quantity, decimal callbackRate)
        {
            if (futuresClient == null) return;

            try
            {
                var order = await futuresClient.PlaceTrailingStopMarketAsync (symbol, "SELL", quantity, callbackRate);
                if (order != null)
                {
                    _logger?.Invoke ($"📈 Фьючерсный трейлинг-стоп {symbol}: callbackRate={callbackRate}%");
                }
                else
                {
                    _logger?.Invoke ($"⚠️ Не удалось выставить трейлинг-стоп для {symbol}");
                }
            }
            catch (Exception ex)
            {
                _logger?.Invoke ($"❌ Ошибка трейлинг-стопа {symbol}: {ex.Message}");
            }
        }
    }
}