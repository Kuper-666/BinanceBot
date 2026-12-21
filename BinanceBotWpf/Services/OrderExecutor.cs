using BinanceBotWpf.Models;
using BinanceBotWpf.Risk;
using BinanceBotWpf.ViewModels;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace BinanceBotWpf.Services
{
    /// <summary>
    /// Handles buy and sell order execution with cooldown management.
    ///
    /// Учёт ведётся по фактическому исполнению (fill), а не по выставлению
    /// лимитного ордера: позиция создаётся/закрывается только когда биржа
    /// подтвердила исполнение (status FILLED / PARTIALLY_FILLED, executedQty,
    /// средняя цена из cummulativeQuoteQty / executedQty). Неисполненные
    /// ордера лежат в реестре pending и сверяются в ReconcilePendingOrdersAsync
    /// (вызывается из ProtectorLoop TradingService каждые ~10 секунд):
    /// по истечении TTL ордер отменяется, частично исполненная часть
    /// учитывается, позиция при отменённой продаже возвращается в учёт
    /// (она и не удалялась до fill).
    /// </summary>
    public class OrderExecutor
    {
        private readonly BinanceClient _client;
        private readonly IAiRiskEngine _aiRiskEngine;
        private readonly IPositionManager _positionManager;
        private readonly IRiskManager _riskManager;
        private readonly Func<CancellationToken> _getCancellationToken;
        private readonly Func<string, Task> _sendNotification;
        private Func<string, decimal> _getPrice;

        private MainWindowViewModel _ui;

        private readonly Dictionary<string, DateTime> _lastBuyTime = new ();
        private readonly List<DateTime> _recentTradeTimes = new ();
        private readonly object _cooldownLock = new ();

        public int BuyCooldownMinutes { get; set; } = 15;
        public int MaxTradesPerHour { get; set; } = 3;

        /// <summary>TTL лимитного ордера на вход: неисполненный за это время отменяется.</summary>
        public TimeSpan BuyOrderTtl { get; set; } = TimeSpan.FromMinutes (30);

        /// <summary>TTL лимитного ордера на выход: продажа агрессивная, ждать долго нельзя.</summary>
        public TimeSpan SellOrderTtl { get; set; } = TimeSpan.FromMinutes (5);

        /// <summary>Сколько ждать немедленного исполнения после выставления ордера.</summary>
        public TimeSpan ImmediateFillWait { get; set; } = TimeSpan.FromSeconds (10);

        private class PendingOrder
        {
            public string Symbol;
            public long OrderId;
            public string Side; // BUY / SELL
            public decimal RequestedQty;
            public decimal LimitPrice;
            public DateTime PlacedAtUtc;
            public decimal AccountedExecutedQty; // уже учтённая часть исполнения
            // Для BUY: параметры будущей позиции
            public decimal StopLossPrice;
            public decimal TakeProfitPrice;
            public decimal RiskAmount;
            public decimal RiskPercent;
            public decimal RiskRewardRatio;
            // Для SELL: снимок позиции на момент выставления
            public decimal EntryPrice;
            public DateTime OpenTime;
            public string Reason;
        }

        private readonly Dictionary<long, PendingOrder> _pendingOrders = new ();
        private readonly object _pendingLock = new ();

        public OrderExecutor(
            BinanceClient client,
            IAiRiskEngine aiRiskEngine,
            IPositionManager positionManager,
            IRiskManager riskManager,
            Func<CancellationToken> getCancellationToken,
            Func<string, Task> sendNotification)
        {
            _client = client;
            _aiRiskEngine = aiRiskEngine;
            _positionManager = positionManager;
            _riskManager = riskManager;
            _getCancellationToken = getCancellationToken;
            _sendNotification = sendNotification;
        }

        public void SetViewModel(MainWindowViewModel ui)
        {
            _ui = ui;
        }

        public void SetPriceProvider(Func<string, decimal> getPrice)
        {
            _getPrice = getPrice;
        }

        public Dictionary<string, DateTime> GetLastBuyTimes()
        {
            lock (_cooldownLock)
            {
                return new Dictionary<string, DateTime> (_lastBuyTime);
            }
        }

        public List<DateTime> GetRecentTradeTimes()
        {
            lock (_cooldownLock)
            {
                return new List<DateTime> (_recentTradeTimes);
            }
        }

        public void RestoreCooldowns(Dictionary<string, DateTime> lastBuyTimes, List<DateTime> recentTradeTimes)
        {
            lock (_cooldownLock)
            {
                _lastBuyTime.Clear ();
                foreach (KeyValuePair<string, DateTime> kvp in lastBuyTimes)
                {
                    if (DateTime.UtcNow - kvp.Value < TimeSpan.FromMinutes (15))
                        _lastBuyTime[kvp.Key] = kvp.Value;
                }

                _recentTradeTimes.Clear ();
                foreach (DateTime t in recentTradeTimes)
                {
                    if (DateTime.UtcNow - t < TimeSpan.FromHours (1))
                        _recentTradeTimes.Add (t);
                }
            }
        }

        private decimal GetCurrentPrice(string symbol)
        {
            if (_getPrice != null) return _getPrice (symbol);
            return 0m;
        }

        private bool HasPendingOrder(string symbol, string side)
        {
            lock (_pendingLock)
            {
                foreach (PendingOrder pending in _pendingOrders.Values)
                {
                    if (pending.Symbol == symbol && pending.Side == side)
                        return true;
                }
            }
            return false;
        }

        private static decimal ParseDecimal(JObject obj, string field)
        {
            if (obj == null || obj[field] == null) return 0m;
            decimal value;
            if (decimal.TryParse (obj[field].ToString (), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                return value;
            return 0m;
        }

        private static long ParseOrderId(JObject order)
        {
            if (order == null || order["orderId"] == null) return 0;
            long id;
            if (long.TryParse (order["orderId"].ToString (), out id))
                return id;
            return 0;
        }

        /// <summary>
        /// Короткое ожидание немедленного исполнения: опрашивает статус ордера,
        /// пока он не станет терминальным или не истечёт ImmediateFillWait.
        /// Возвращает последний известный объект ордера (может быть NEW).
        /// </summary>
        private async Task<JObject> WaitForFillAsync(string symbol, long orderId, JObject initialOrder)
        {
            JObject current = initialOrder;
            DateTime deadline = DateTime.UtcNow + ImmediateFillWait;
            while (DateTime.UtcNow < deadline)
            {
                string status = current?["status"]?.ToString () ?? "";
                if (status == "FILLED" || status == "CANCELED" || status == "EXPIRED" || status == "REJECTED")
                    return current;
                if (orderId <= 0)
                    return current;

                await Task.Delay (2000);
                JObject fetched = await _client.GetOrderAsync (symbol, orderId);
                if (fetched != null)
                    current = fetched;
            }
            return current;
        }

        /// <summary>
        /// Учитывает вновь исполненную часть pending-ордера. Вызывается и при
        /// немедленном исполнении, и из reconciliation. Идемпотентно по
        /// AccountedExecutedQty: повторный вызов с тем же executedQty ничего не делает.
        /// </summary>
        private async Task ApplyFillAsync(PendingOrder pending, JObject orderState)
        {
            decimal executedQty = ParseDecimal (orderState, "executedQty");
            decimal quoteQty = ParseDecimal (orderState, "cummulativeQuoteQty");
            decimal deltaQty = executedQty - pending.AccountedExecutedQty;
            if (deltaQty <= 0)
                return;

            decimal avgPrice = executedQty > 0 && quoteQty > 0
                ? quoteQty / executedQty
                : pending.LimitPrice;
            pending.AccountedExecutedQty = executedQty;

            if (pending.Side == "BUY")
            {
                OpenPosition pos;
                if (_positionManager.TryGet (pending.Symbol, out pos) && pos.Quantity > 0)
                {
                    // Докупка к существующей позиции: средневзвешенная цена входа.
                    decimal totalQty = pos.Quantity + deltaQty;
                    pos.EntryPrice = ( pos.EntryPrice * pos.Quantity + avgPrice * deltaQty ) / totalQty;
                    pos.Quantity = totalQty;
                    pos.HighestPrice = Math.Max (pos.HighestPrice, avgPrice);
                    pos.HighestPriceSinceOpen = Math.Max (pos.HighestPriceSinceOpen, avgPrice);
                }
                else
                {
                    pos = new OpenPosition
                    {
                        Symbol = pending.Symbol,
                        Quantity = deltaQty,
                        EntryPrice = avgPrice,
                        OpenTime = DateTime.UtcNow,
                        StopLossPrice = pending.StopLossPrice,
                        TakeProfitPrice = pending.TakeProfitPrice,
                        HighestPrice = avgPrice,
                        HighestPriceSinceOpen = avgPrice,
                        OcoOrderListId = 0
                    };
                }
                await _positionManager.AddOrUpdateAsync (pending.Symbol, pos);
                _ui?.AddLog ($"✅ Исполнена покупка {deltaQty} {pending.Symbol} по средней {avgPrice:F4} (ордер {pending.OrderId})");
                _ui?.UpdatePositionsStatus (_positionManager.Count, _ui?.MaxConcurrentTrades ?? 3, _positionManager.GetSymbols ());
                await _sendNotification ($"🟢 <b>ПОКУПКА ИСПОЛНЕНА</b>\n" +
                    $"📊 {pending.Symbol}\n" +
                    $"💵 Средняя цена: {avgPrice:F4}\n" +
                    $"📦 Количество: {deltaQty}\n" +
                    $"🛡 SL: {pending.StopLossPrice:F4}\n" +
                    $"🎯 TP: {pending.TakeProfitPrice:F4}\n" +
                    $"⚖️ Бюджет убытка: {pending.RiskAmount:F2} USDC ({pending.RiskPercent:P2})");
            }
            else
            {
                decimal fee = TradeCosts.Fees (pending.EntryPrice, avgPrice, deltaQty);
                decimal pnl = TradeCosts.NetPnL (pending.EntryPrice, avgPrice, deltaQty);
                decimal pnlPct = TradeCosts.NetPnLPercent (pending.EntryPrice, avgPrice, deltaQty);

                _ui?.AddLog ($"✅ Исполнена продажа {deltaQty} {pending.Symbol} по средней {avgPrice:F4}: PnL {pnl:F2} ({pnlPct:F2}%), комиссия {fee:F2}");

                TradeLog trade = new TradeLog
                {
                    Symbol = pending.Symbol,
                    EntryPrice = pending.EntryPrice,
                    ExitPrice = avgPrice,
                    Quantity = deltaQty,
                    PnL = pnl,
                    PnLPercent = pnlPct,
                    OpenTime = pending.OpenTime,
                    CloseTime = DateTime.UtcNow,
                    Reason = pending.Reason,
                    Duration = DateTime.UtcNow - pending.OpenTime,
                    Action = "SELL_CLOSE"
                };
                _ui?.AddTradeToHistory (trade);
                _riskManager.RecordTrade (pnl);

                OpenPosition pos;
                if (_positionManager.TryGet (pending.Symbol, out pos))
                {
                    pos.Quantity -= deltaQty;
                    if (pos.Quantity <= 0.000001m)
                    {
                        await _positionManager.RemoveAsync (pending.Symbol);
                    }
                    else
                    {
                        await _positionManager.AddOrUpdateAsync (pending.Symbol, pos);
                        _ui?.AddLog ($"{pending.Symbol}: продано частично, в позиции осталось {pos.Quantity}");
                    }
                }
                _ui?.UpdatePositionsStatus (_positionManager.Count, _ui?.MaxConcurrentTrades ?? 3, _positionManager.GetSymbols ());

                string emoji = pnl >= 0 ? "🟢" : "🔴";
                string pnlSign = pnl >= 0 ? "+" : "";
                string pnlPctSign = pnlPct >= 0 ? "+" : "";
                await _sendNotification ($"{emoji} <b>ПРОДАЖА ИСПОЛНЕНА</b>\n" +
                    $"📊 {pending.Symbol}\n" +
                    $"💵 Вход: {pending.EntryPrice:F4} → Выход: {avgPrice:F4}\n" +
                    $"📦 Количество: {deltaQty}\n" +
                    $"📈 PnL: {pnlSign}{pnl:F2} USDC ({pnlPctSign}{pnlPct:F2}%)");
            }
        }

        /// <summary>
        /// Сверка pending-ордеров с биржей: учитывает исполнения, отменяет
        /// ордера старше TTL (BuyOrderTtl / SellOrderTtl) и убирает терминальные
        /// из реестра. Позиция при отменённой/истёкшей продаже остаётся в учёте.
        /// Вызывать периодически (ProtectorLoop, ~10 секунд).
        /// </summary>
        public async Task ReconcilePendingOrdersAsync()
        {
            List<PendingOrder> snapshot = new List<PendingOrder> ();
            lock (_pendingLock)
            {
                snapshot.AddRange (_pendingOrders.Values);
            }
            if (snapshot.Count == 0)
                return;

            foreach (PendingOrder pending in snapshot)
            {
                try
                {
                    JObject state = await _client.GetOrderAsync (pending.Symbol, pending.OrderId);
                    if (state == null)
                        continue;

                    string status = state["status"]?.ToString () ?? "";
                    await ApplyFillAsync (pending, state);

                    bool terminal = status == "FILLED" || status == "CANCELED" || status == "EXPIRED" || status == "REJECTED";
                    if (terminal)
                    {
                        lock (_pendingLock)
                        {
                            _pendingOrders.Remove (pending.OrderId);
                        }
                        if (status != "FILLED" && pending.Side == "SELL")
                            _ui?.AddLog ($"⚠️ {pending.Symbol}: ордер продажи {pending.OrderId} {status}, позиция возвращена в учёт (остаток не продан)");
                        continue;
                    }

                    TimeSpan ttl = pending.Side == "BUY" ? BuyOrderTtl : SellOrderTtl;
                    if (DateTime.UtcNow - pending.PlacedAtUtc > ttl)
                    {
                        _ui?.AddLog ($"⏰ {pending.Symbol}: ордер {pending.Side} {pending.OrderId} старше TTL ({ttl.TotalMinutes:F0} мин), отменяю");
                        bool canceled = await _client.CancelOrder (pending.Symbol, pending.OrderId);
                        JObject finalState = await _client.GetOrderAsync (pending.Symbol, pending.OrderId);
                        if (finalState != null)
                        {
                            await ApplyFillAsync (pending, finalState);
                            string finalStatus = finalState["status"]?.ToString () ?? "";
                            if (finalStatus == "FILLED" || finalStatus == "CANCELED" || finalStatus == "EXPIRED" || finalStatus == "REJECTED")
                            {
                                lock (_pendingLock)
                                {
                                    _pendingOrders.Remove (pending.OrderId);
                                }
                                if (pending.Side == "SELL" && finalStatus != "FILLED")
                                    _ui?.AddLog ($"⚠️ {pending.Symbol}: продажа по TTL отменена, позиция остаётся в учёте и будет защищаться стопом/сигналом повторно");
                                continue;
                            }
                        }
                        if (!canceled)
                            _ui?.AddLog ($"⚠️ {pending.Symbol}: не удалось отменить ордер {pending.OrderId} по TTL, повторю на следующей сверке");
                    }
                }
                catch (Exception ex)
                {
                    _ui?.AddLog ($"⚠️ Сверка ордера {pending.OrderId} ({pending.Symbol}): {ex.Message}");
                }
            }
        }

        public async Task ExecuteBuyAsync(string symbol, Dictionary<string, decimal> indicators, decimal currentBalance)
        {
            if (!indicators.ContainsKey ("price")) return;

            if (HasPendingOrder (symbol, "BUY"))
            {
                _ui?.AddLog ($"{symbol}: BUY пропущен — уже есть неисполненный ордер на вход, ждём fill или TTL");
                return;
            }

            decimal price = indicators["price"];
            decimal rsi = indicators.ContainsKey ("rsi") ? indicators["rsi"] : 50;
            decimal fastSma = indicators.ContainsKey ("fastSma") ? indicators["fastSma"] : 0;
            decimal slowSma = indicators.ContainsKey ("slowSma") ? indicators["slowSma"] : 0;
            decimal macdHist = indicators.ContainsKey ("macdHist") ? indicators["macdHist"] : 0;
            decimal bbWidth = indicators.ContainsKey ("bbWidth") ? indicators["bbWidth"] : 0.05m;
            decimal volumeRatio = indicators.ContainsKey ("volumeRatio") ? indicators["volumeRatio"] : 1.0m;
            decimal obv = indicators.ContainsKey ("obv") ? indicators["obv"] : 0;

            AiRiskResult aiRisk = await _aiRiskEngine.CalculateRiskAsync (
                symbol, currentBalance, price, fastSma, slowSma, rsi, volumeRatio, macdHist, bbWidth, obv);

            _ui?.AddLog ($"{symbol}: Риск={aiRisk.RiskPerTradePercent:P1} TP={aiRisk.TakeProfitPercent:P2} SL={aiRisk.StopLossPercent:P2} R/R={aiRisk.RiskRewardRatio:F1}");

            decimal riskPerTrade = aiRisk.RiskPerTradePercent;
            decimal riskRewardRatio = aiRisk.RiskRewardRatio;
            // Бюджет убытка на сделку, а не сумма сделки.
            decimal riskBudget = RiskCalculator.CalculateRiskAmount (currentBalance, riskPerTrade);

            decimal adaptiveSlMult = indicators.ContainsKey ("adaptiveSlMultiplier") ? indicators["adaptiveSlMultiplier"] : 1.0m;
            decimal slPct = aiRisk.StopLossPercent * adaptiveSlMult;
            // Адаптивный множитель расширяет только стоп; TP считается от исходного
            // процента, чтобы защита не отодвигала цель.
            decimal slPrice = price * ( 1 - slPct );
            decimal tpPrice = price * ( 1 + aiRisk.TakeProfitPercent );

            if (aiRisk.TakeProfitPercent < 0.004m)
            {
                _ui?.AddLog ($"{symbol}: BUY пропущен — TP {aiRisk.TakeProfitPercent:P2} < минимального 0.4%");
                return;
            }

            (decimal stepSize, decimal minQty) = await _client.GetLotSizeAsync (symbol);
            decimal symbolMinNotional = await _client.GetMinNotionalAsync (symbol);
            (decimal qty, RiskCalculator.QuantityResult qtyResult) = RiskCalculator.CalculatePositionQuantityFromRisk (
                riskBudget, price, slPrice, stepSize, minQty, currentBalance, symbolMinNotional);

            switch (qtyResult)
            {
                case RiskCalculator.QuantityResult.InsufficientBalanceForMinNotional:
                    _ui?.AddLog ($"{symbol}: BUY пропущен — баланс {currentBalance:F2} USDC ниже минимального ордера {symbolMinNotional} USDC");
                    return;
                case RiskCalculator.QuantityResult.BelowMinNotionalWithinRiskLimit:
                    _ui?.AddLog ($"{symbol}: BUY пропущен — позиция по бюджету убытка {riskBudget:F2} USDC при стопе {slPct:P2} ниже MIN_NOTIONAL {symbolMinNotional} USDC; до минимума не поднимаем, риск не превышаем");
                    return;
                case RiskCalculator.QuantityResult.ZeroQuantityAfterRounding:
                    _ui?.AddLog ($"{symbol}: BUY пропущен — нулевое количество после округления");
                    return;
                case RiskCalculator.QuantityResult.ExceedsAvailableBalance:
                    _ui?.AddLog ($"{symbol}: BUY пропущен — ордер превышает доступный баланс {currentBalance:F2} USDC");
                    return;
            }

            string cooldownMessage = null;
            string limitMessage = null;
            lock (_cooldownLock)
            {
                TimeSpan cooldown = TimeSpan.FromMinutes (BuyCooldownMinutes);
                if (_lastBuyTime.TryGetValue (symbol, out DateTime lastTime) && DateTime.UtcNow - lastTime < cooldown)
                {
                    cooldownMessage = $"{symbol}: BUY проигнорирован — кулдаун ({( cooldown - ( DateTime.UtcNow - lastTime ) ).TotalSeconds:F0} сек)";
                }

                _recentTradeTimes.RemoveAll (t => DateTime.UtcNow - t > TimeSpan.FromHours (1));
                if (_recentTradeTimes.Count >= MaxTradesPerHour)
                {
                    limitMessage = $"{symbol}: BUY пропущен — глобальный лимит {MaxTradesPerHour} сделок/час";
                }
            }

            if (cooldownMessage != null)
            {
                _ui?.AddLog (cooldownMessage);
                return;
            }
            if (limitMessage != null)
            {
                _ui?.AddLog (limitMessage);
                return;
            }

            _ui?.AddLog ($"{symbol}: бюджет убытка={riskBudget:F2} ({riskPerTrade:P2}), нотионал={qty * price:F2}, SL={slPrice:F4} (-{slPct:P2}), TP={tpPrice:F4} (+{aiRisk.TakeProfitPercent:P2}), R/R 1:{riskRewardRatio:F1}");

            decimal tickSize = await _client.GetTickSizeAsync (symbol);
            decimal limitPrice = price * 0.998m;
            if (tickSize > 0)
                limitPrice = Math.Floor (limitPrice / tickSize) * tickSize;

            _ui?.AddLog ($"Ордер на покупку {qty} {symbol} | лимит {limitPrice:F4} ( рынок {price:F4}, -0.2%), TTL {BuyOrderTtl.TotalMinutes:F0} мин");

            JObject order = null;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                order = await _client.PlaceLimitOrder (symbol, "BUY", qty, limitPrice);
                if (order != null) break;

                if (attempt < 3)
                {
                    int delayMs = (int)Math.Pow (2, attempt) * 1000;
                    _ui?.AddLog ($"⚠️ {symbol}: BUY попытка {attempt}/3 не удалась, повтор через {delayMs / 1000}с...");
                    await Task.Delay (delayMs);
                }
            }

            if (order == null)
            {
                _ui?.AddLog ($"❌ {symbol}: BUY ордер ОТКЛОНЁН биржей — {qty} @ {limitPrice:F4}. Кулдаун НЕ засчитан.");
                return;
            }

            lock (_cooldownLock)
            {
                _lastBuyTime[symbol] = DateTime.UtcNow;
                _recentTradeTimes.Add (DateTime.UtcNow);
            }

            PendingOrder pending = new PendingOrder
            {
                Symbol = symbol,
                OrderId = ParseOrderId (order),
                Side = "BUY",
                RequestedQty = qty,
                LimitPrice = limitPrice,
                PlacedAtUtc = DateTime.UtcNow,
                AccountedExecutedQty = 0m,
                StopLossPrice = slPrice,
                TakeProfitPrice = tpPrice,
                RiskAmount = riskBudget,
                RiskPercent = riskPerTrade,
                RiskRewardRatio = riskRewardRatio
            };

            JObject state = await WaitForFillAsync (symbol, pending.OrderId, order);
            await ApplyFillAsync (pending, state);

            string status = state?["status"]?.ToString () ?? "";
            if (status == "FILLED" || status == "CANCELED" || status == "EXPIRED" || status == "REJECTED")
            {
                if (status != "FILLED")
                    _ui?.AddLog ($"⚠️ {symbol}: ордер покупки {pending.OrderId} {status}, позиция создана только на исполненную часть");
                return;
            }

            lock (_pendingLock)
            {
                _pendingOrders[pending.OrderId] = pending;
            }
            _ui?.AddLog ($"⏳ {symbol}: ордер покупки {pending.OrderId} выставлен и ждёт исполнения (TTL {BuyOrderTtl.TotalMinutes:F0} мин); позиция появится только после fill");
        }

        public async Task ExecuteSellAsync(string symbol, string reason = "Сигнал Продажа")
        {
            if (!_positionManager.TryGet (symbol, out OpenPosition pos)) return;

            if (HasPendingOrder (symbol, "SELL"))
            {
                _ui?.AddLog ($"{symbol}: SELL пропущен — уже есть неисполненный ордер на выход, ждём fill или TTL");
                return;
            }

            string asset = symbol.Replace ("USDC", "").Replace ("USDT", "");
            decimal price = GetCurrentPrice (symbol);

            decimal spotBalance = await _client.GetAccountBalanceAsync (asset);

            if (spotBalance < pos.Quantity * 0.99m)
            {
                _ui?.AddLog ($"{symbol}: на споте {spotBalance:F8} {asset}, нужно {pos.Quantity:F8}. Проверяю Earn...");

                JArray earnPositions = await _client.GetFlexibleEarnBalanceAsync ();
                if (earnPositions != null)
                {
                    JObject earnPos = null;
                    foreach (JObject p in earnPositions)
                    {
                        if (p["asset"]?.ToString () == asset)
                        {
                            earnPos = p;
                            break;
                        }
                    }

                    if (earnPos != null)
                    {
                        decimal earnAmount = decimal.Parse (earnPos["totalAmount"]?.ToString () ?? "0", NumberStyles.Float, CultureInfo.InvariantCulture);
                        _ui?.AddLog ($"   В Earn: {earnAmount:F8} {asset}");

                        if (earnAmount > 0)
                        {
                            decimal needToRedeem = Math.Min (pos.Quantity - spotBalance, earnAmount);
                            _ui?.AddLog ($"   Выкупаю {needToRedeem:F8} {asset} из Earn...");
                            bool redeemed = await _client.RedeemFlexibleEarnWithWaitAsync (asset, needToRedeem);
                            if (redeemed)
                            {
                                CancellationToken ct = _getCancellationToken ();
                                await Task.Delay (2000, ct);
                                spotBalance = await _client.GetAccountBalanceAsync (asset);
                                _ui?.AddLog ($"   После выкупа на споте: {spotBalance:F8} {asset}");
                            }
                            else
                            {
                                _ui?.AddLog ($"   Не удалось выкупить из Earn");
                            }
                        }
                    }
                }
            }

            decimal qtyToSell = Math.Min (pos.Quantity, spotBalance);
            if (qtyToSell <= 0.000001m)
            {
                // Позицию НЕ удаляем: актив может быть заблокирован в другом
                // ордере или Earn; удаление учёта прячет проблему.
                _ui?.AddLog ($"⚠️ {symbol}: нет свободного актива для продажи (ни на споте, ни в Earn); позиция остаётся в учёте, нужна ручная сверка");
                return;
            }

            decimal stepSize = await _client.GetStepSizeAsync (symbol);
            if (stepSize > 0)
            {
                qtyToSell = Math.Floor (qtyToSell / stepSize) * stepSize;
                if (qtyToSell <= 0)
                {
                    _ui?.AddLog ($"⚠️ {symbol}: на споте {spotBalance} {asset} (позиция {pos.Quantity}), недостаточно для продажи (шаг лота {stepSize}); позиция остаётся в учёте");
                    return;
                }
            }

            decimal symbolMinNotional = await _client.GetMinNotionalAsync (symbol);
            if (qtyToSell * price < symbolMinNotional)
            {
                // Поднимать продажу выше размера позиции нельзя: продали бы чужой актив.
                // Если на споте есть ещё актив сверх позиции — это не часть этой сделки.
                _ui?.AddLog ($"⚠️ {symbol}: SELL невозможен — нотионал {qtyToSell * price:F2} USDC ниже MIN_NOTIONAL {symbolMinNotional} USDC; позиция остаётся в учёте (пыль, нужна ручная продажа/конвертация)");
                return;
            }

            if (pos.OcoOrderListId != 0)
            {
                await _client.CancelOcoOrder (symbol, pos.OcoOrderListId);
            }

            decimal tickSize = await _client.GetTickSizeAsync (symbol);
            // Агрессивный лимит ниже рынка: выход по стопу/сигналу должен
            // исполняться, а не висеть выше рынка. -0.2% — плата за гарантированный fill.
            decimal limitPrice = price * 0.998m;
            if (tickSize > 0)
                limitPrice = Math.Floor (limitPrice / tickSize) * tickSize;

            _ui?.AddLog ($"Ордер на продажу {qtyToSell} {symbol} | лимит {limitPrice:F4} ( рынок {price:F4}, -0.2%), TTL {SellOrderTtl.TotalMinutes:F0} мин");

            JObject sellOrder = null;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                sellOrder = await _client.PlaceLimitOrder (symbol, "SELL", qtyToSell, limitPrice);
                if (sellOrder != null) break;

                if (attempt < 3)
                {
                    int delayMs = (int)Math.Pow (2, attempt) * 1000;
                    _ui?.AddLog ($"⚠️ {symbol}: SELL попытка {attempt}/3 не удалась, повтор через {delayMs / 1000}с...");
                    await Task.Delay (delayMs);
                }
            }

            if (sellOrder == null)
            {
                _ui?.AddLog ($"❌ {symbol}: SELL ордер ОТКЛОНЁН биржей — {qtyToSell} @ {limitPrice:F4}; позиция остаётся в учёте");
                return;
            }

            PendingOrder pending = new PendingOrder
            {
                Symbol = symbol,
                OrderId = ParseOrderId (sellOrder),
                Side = "SELL",
                RequestedQty = qtyToSell,
                LimitPrice = limitPrice,
                PlacedAtUtc = DateTime.UtcNow,
                AccountedExecutedQty = 0m,
                EntryPrice = pos.EntryPrice,
                OpenTime = pos.OpenTime,
                Reason = reason
            };

            JObject state = await WaitForFillAsync (symbol, pending.OrderId, sellOrder);
            await ApplyFillAsync (pending, state);

            string status = state?["status"]?.ToString () ?? "";
            if (status == "FILLED" || status == "CANCELED" || status == "EXPIRED" || status == "REJECTED")
            {
                if (status != "FILLED")
                    _ui?.AddLog ($"⚠️ {symbol}: ордер продажи {pending.OrderId} {status}, непроданный остаток позиции остаётся в учёте");
                return;
            }

            lock (_pendingLock)
            {
                _pendingOrders[pending.OrderId] = pending;
            }
            _ui?.AddLog ($"⏳ {symbol}: ордер продажи {pending.OrderId} выставлен и ждёт исполнения (TTL {SellOrderTtl.TotalMinutes:F0} мин); позиция закроется только после fill");
        }
    }
}
