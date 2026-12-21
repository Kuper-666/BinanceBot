using BinanceBotWpf.Models;
using BinanceBotWpf.ViewModels;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace BinanceBotWpf.Services
{
    public class RiskCalculator
    {
        private readonly BinanceClient _client;
        private readonly MainWindowViewModel _ui;
        private readonly Action<string> _logger;

        public RiskCalculator(BinanceClient client, MainWindowViewModel ui, Action<string> logger)
        {
            _client = client;
            _ui = ui;
            _logger = logger;
        }

        public Task<decimal> CalculateDynamicRiskAsync(decimal totalBalance, decimal baseRisk, decimal volatility, int aiRiskLevel = 2)
        {
            volatility = Math.Clamp (volatility, 0.005m, 0.30m);
            decimal riskMultiplier = Math.Max (0.2m, 1 - ( volatility - 0.02m ) * 10);

            // Учитываем ИИ уровень риска (1 = Low, 2 = Medium, 3 = High)
            if (aiRiskLevel == 1) riskMultiplier *= 1.2m; // Повышаем риск
            else if (aiRiskLevel == 3) riskMultiplier *= 0.5m; // Снижаем риск

            decimal adjustedRisk = Math.Clamp (baseRisk * riskMultiplier, 0.02m, 0.25m);
            _logger?.Invoke ($"📊 Волатильность: {volatility:P2}, ИИ Риск: {( aiRiskLevel == 1 ? "Низкий" : ( aiRiskLevel == 3 ? "Высокий" : "Средний" ) )}, скорректированный риск: {adjustedRisk:P2}");
            return Task.FromResult (totalBalance * adjustedRisk);
        }

        public async Task<decimal> CalculateAtrAsync(string symbol, int period = 14)
        {
            return await _client.GetATRAsync (symbol, period);
        }

        public enum QuantityResult
        {
            Ok,
            InsufficientBalanceForMinNotional,
            ZeroQuantityAfterRounding,
            ExceedsAvailableBalance,
            BelowMinNotionalWithinRiskLimit
        }

        /// <summary>
        /// Размер позиции от бюджета убытка: qty = riskBudget / (entry - stop),
        /// с капом нотионала долей баланса. Если результат ниже MIN_NOTIONAL —
        /// сделка пропускается (BelowMinNotionalWithinRiskLimit), а не поднимается
        /// до минимума ценой превышения риска. Чистая функция, тестируется без биржи.
        /// </summary>
        public static (decimal Quantity, QuantityResult Result) CalculatePositionQuantityFromRisk(
            decimal riskBudget, decimal entryPrice, decimal stopPrice, decimal stepSize, decimal minQty,
            decimal currentBalance, decimal minNotional = 6m, decimal maxNotionalPercent = 0.25m)
        {
            if (entryPrice <= 0 || stepSize <= 0 || minQty < 0 || riskBudget <= 0)
                return (0, QuantityResult.ZeroQuantityAfterRounding);
            if (currentBalance < minNotional)
                return (0, QuantityResult.InsufficientBalanceForMinNotional);

            decimal stopDistance = entryPrice - stopPrice;
            if (stopDistance <= 0)
                return (0, QuantityResult.ZeroQuantityAfterRounding);

            decimal qtyByRisk = riskBudget / stopDistance;
            decimal maxNotional = currentBalance * Math.Clamp (maxNotionalPercent, 0.01m, 1m);
            decimal qtyByNotionalCap = maxNotional / entryPrice;
            decimal qtyRaw = Math.Min (qtyByRisk, qtyByNotionalCap);
            decimal qty = Math.Floor (qtyRaw / stepSize) * stepSize;

            if (qty < minQty || qty * entryPrice < minNotional)
                return (0, QuantityResult.BelowMinNotionalWithinRiskLimit);
            if (qty * entryPrice > currentBalance)
                return (0, QuantityResult.ExceedsAvailableBalance);
            return (qty, QuantityResult.Ok);
        }

        /// <summary>
        /// Устаревший расчёт, где riskAmount трактовался как сумма сделки и
        /// принудительно поднимался до MIN_NOTIONAL. Оставлен только для
        /// совместимости вызовов вне основного флоу; новая логика —
        /// CalculatePositionQuantityFromRisk. Здесь подъём до минимума убран:
        /// ниже MIN_NOTIONAL возвращается BelowMinNotionalWithinRiskLimit.
        /// </summary>
        public static (decimal Quantity, QuantityResult Result) CalculatePositionQuantity(
            decimal riskAmount, decimal price, decimal stepSize, decimal minQty, decimal currentBalance, decimal minNotional = 6m)
        {
            if (price <= 0 || stepSize <= 0 || minQty < 0)
                return (0, QuantityResult.ZeroQuantityAfterRounding);
            if (currentBalance < minNotional)
                return (0, QuantityResult.InsufficientBalanceForMinNotional);

            decimal qty = Math.Floor (( riskAmount / price ) / stepSize) * stepSize;
            if (qty < minQty || qty * price < minNotional)
                return (0, QuantityResult.BelowMinNotionalWithinRiskLimit);
            if (qty * price > currentBalance)
                return (0, QuantityResult.ExceedsAvailableBalance);
            return (qty, QuantityResult.Ok);
        }

        public async Task<decimal> CalculatePositionSizeAsync(string symbol, decimal riskCapital, decimal price)
        {
            decimal atr = await CalculateAtrAsync (symbol);
            if (atr <= 0) atr = price * 0.02m;
            decimal positionSize = riskCapital / atr; // размер в единицах актива
            decimal rawQty = positionSize / price;
            var (stepSize, minQty) = await _client.GetLotSizeAsync (symbol);
            decimal qty = Math.Floor (rawQty / stepSize) * stepSize;
            qty = Math.Round (qty, 8);
            return qty;
        }

        /// <summary>
        /// Единый расчёт SL/TP: сначала пытаемся через ATR, затем fallback на фиксированный процент.
        /// Возвращает (StopLossPrice, TakeProfitPrice, StopLossPercent).
        /// </summary>
        public async Task<(decimal SlPrice, decimal TpPrice, decimal SlPercent)> CalculateStopLossAndTakeProfitAsync(
            string symbol, decimal entryPrice, decimal riskRewardRatio, decimal fallbackSlPercent)
        {
            decimal atr = 0;
            try { atr = await CalculateAtrAsync (symbol); } catch { }

            decimal slDistance;
            if (atr > 0 && atr / entryPrice < 0.15m)
            {
                slDistance = atr * 1.5m;
            }
            else
            {
                slDistance = entryPrice * fallbackSlPercent;
            }

            decimal slPrice = entryPrice - slDistance;
            decimal tpPrice = entryPrice + slDistance * riskRewardRatio;
            decimal slPct = slDistance / entryPrice;

            return (slPrice, tpPrice, slPct);
        }

        /// <summary>
        /// Расчёт суммы риска: Balance * RiskPerTradePercent (жёсткий лимит 1%)
        /// </summary>
        public static decimal CalculateRiskAmount(decimal balance, decimal riskPerTradePercent)
        {
            return balance * Math.Clamp (riskPerTradePercent, 0.005m, 0.02m);
        }
    }
}