using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace BinanceBotWpf.Models
{
    /// <summary>
    /// Централизованные настройки торговой стратегии
    /// </summary>
    public class TradingSettings
    {
        // Настройки SMA
        public int FastSmaPeriod { get; set; } = 13;
        public int SlowSmaPeriod { get; set; } = 34;

        // Настройки RSI
        public int RsiPeriod { get; set; } = 14;
        public int RsiOversold { get; set; } = 30;
        public int RsiOverbought { get; set; } = 70;

        // Настройки управления капиталом
        public decimal RiskPerTradePercent { get; set; } = 0.12m;  // 12% риска на сделку (MIN_NOTIONAL покрытие)
        public decimal RiskRewardRatio { get; set; } = 3.0m;       // Соотношение риск/прибыль 1:3
        public decimal MinTradeAmount { get; set; } = 10m;        // Минимальная сумма сделки
        public decimal MaxTradeAmount { get; set; } = 50m;        // Максимальная сумма сделки
        public int MaxConcurrentTrades { get; set; } = 2;         // Максимум открытых позиций

        // Настройки защиты (StopLossPercent вычисляется динамически через ATR или RiskAmount)
        public decimal StopLossPercent { get; set; } = 0.01m;     // 1% — wider for 1h timeframe
        public decimal TakeProfitPercent { get; set; } = 0.02m;   // 2% — realistic for altcoins
        public decimal TrailingStopPercent { get; set; } = 0.01m;  // 1%
        public decimal PartialCloseProfit { get; set; } = 0.05m;   // 5% - частичная фиксация

        // Настройки сетки (Grid Bot)
        public bool GridBotEnabled { get; set; } = false;
        public string GridSymbol { get; set; } = "DOGEUSDT";      // Пара для сетки
        public decimal GridRangePercent { get; set; } = 0.175m;   // ±17.5% от текущей цены
        public int GridLevels { get; set; } = 12;                 // Количество уровней в каждую сторону
        public decimal TotalInvestmentPercent { get; set; } = 0.85m; // 85% капитала на сетку (оставить на комиссии)
        public bool GridDynamicStep { get; set; } = false;        // Динамический шаг на основе ATR

        // Мульти-таймфрейм
        public string MainTimeframe { get; set; } = "1h";         // Основной таймфрейм для сигнала
        public string EntryTimeframe { get; set; } = "5m";        // Таймфрейм для входа

        // Дополнительные стратегии
        public bool VolumeBreakoutEnabled { get; set; } = false;  // Пробой объёма
        public decimal VolumeBreakoutMultiplier { get; set; } = 2.0m; // Множитель среднего объёма
        public bool DcaEnabled { get; set; } = false;             // DCA (усреднение)
        public int DcaIntervalDays { get; set; } = 3;             // Интервал проверки DCA (дни)
        public decimal DcaMaxDrawdownPercent { get; set; } = 0.30m; // Макс. отклонение для DCA
        public decimal DcaBuyPercent { get; set; } = 0.10m;       // 10% портфеля за покупку DCA

        // Фьючерсы
        public bool FuturesEnabled { get; set; } = false;
        public int FuturesLeverage { get; set; } = 3;             // Плечо по умолчанию
        public bool FuturesIsolatedMargin { get; set; } = true;   // Изолированная маржа
        public bool FuturesHedgeMode { get; set; } = true;        // Hedge Mode
        public decimal FuturesMaxRiskPercent { get; set; } = 0.10m; // Макс. риск на сделку (10%)

        // Эшелоны ИИ (Золотая архитектура) — горячая перезагрузка
        public bool AdaptiveAgentEnabled { get; set; } = true;
        public decimal AdaptiveSlMultiplier { get; set; } = 0.4m;
        public decimal AdaptivePeriodMultiplier { get; set; } = 0.3m;
        public bool SignalValidatorEnabled { get; set; } = true;
        public decimal ValidatorVolumeThreshold { get; set; } = 8.0m;
        public decimal ValidatorAtrThreshold { get; set; } = 0.15m;
        public int ValidatorRsiLow { get; set; } = 20;
        public int ValidatorRsiHigh { get; set; } = 80;
        public bool NewsSentinelEnabled { get; set; } = true;
        public int NewsSentinelBlockMinutes { get; set; } = 5;

        // Режим сигналов (ablation гипотез, см. TradingStrategy):
        // "Auto" — режим рынка определяется по SMA: в тренде разрешён откат по RSI,
        //          в боковике — mean-reversion, против подтверждённого тренда входы запрещены;
        // "TrendOnly" — только трендовая гипотеза: mean-reversion входы в боковике отключены;
        // "MeanReversionOnly" — только mean-reversion в боковике: входы по SMA-кроссоверу отключены.
        // Выходы (обратный кроссовер, подтверждённый RSI>70) режим не блокирует.
        public string SignalRegimeMode { get; set; } = "Auto";

        // Настройки фильтрации
        public bool RequireVolumeConfirmation { get; set; } = true;
        public decimal MinVolumeRatio { get; set; } = 0.8m;
        public bool RequireTrendConfirmation { get; set; } = true;

        // Настройки времени
        public bool RestrictTradingHours { get; set; } = false;
        public int TradingStartHour { get; set; } = 9;   // МСК
        public int TradingEndHour { get; set; } = 23;    // МСК

        // Фильтр по рыночным сессиям
        public bool SessionFilterEnabled { get; set; } = false;
        public bool TradeOnlyEuUs { get; set; } = false;

        // Валюта котировки
        public string QuoteCurrency { get; set; } = "USDC"; // USDC, USDT, Both

        // Путь к файлу настроек
        private static readonly string SettingsPath = Path.Combine (
            AppDomain.CurrentDomain.BaseDirectory, "Data", "trading_settings.json");

        // Дополнительные фильтры
        public bool UseMarketFilter { get; set; } = true;      // Фильтр по рынку
        public bool AvoidNewsTime { get; set; } = true;        // Избегать новостей
        public decimal MinLiquidity { get; set; } = 1_000_000; // Мин. ликвидность

        // Динамический размер позиции
        public bool DynamicPositionSizing { get; set; } = true;
        public decimal MaxPositionPercent { get; set; } = 0.25m; // Макс 25% баланса

        // TradingView Webhook
        public bool TradingViewEnabled { get; set; } = false;
        public string TradingViewSecret { get; set; } = "";
        public int WebhookPort { get; set; } = 8765;

        // Кулдауны и лимиты
        public int BuyCooldownMinutes { get; set; } = 15;
        public int MaxTradesPerHour { get; set; } = 3;
        public int MaxHoldTimeHours { get; set; } = 24;

        // Ужесточение сигналов
        public int RsiExtremeOversold { get; set; } = 30;
        public int RsiExtremeOverbought { get; set; } = 70;
        public decimal MacdMinHistogram { get; set; } = 0.002m;
        public int MinConfirmingIndicators { get; set; } = 2;
        public int LossCooldownMinutes { get; set; } = 30;
        public decimal MinConfidenceToTrade { get; set; } = 0.55m;

        /// <summary>
        /// Сохранить настройки в файл
        /// </summary>
        public async Task SaveAsync()
        {
            try
            {
                string dir = Path.GetDirectoryName (SettingsPath);
                if (!Directory.Exists (dir)) Directory.CreateDirectory (dir);

                string json = JsonSerializer.Serialize (this, new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync (SettingsPath, json);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine ($"Save settings error: {ex.Message}");
            }
        }

        /// <summary>
        /// Загрузить настройки из файла
        /// </summary>
        public static async Task<TradingSettings> LoadAsync()
        {
            if (!File.Exists (SettingsPath))
                return new TradingSettings ();

            try
            {
                string json = await File.ReadAllTextAsync (SettingsPath);
                return JsonSerializer.Deserialize<TradingSettings> (json) ?? new TradingSettings ();
            }
            catch
            {
                return new TradingSettings ();
            }
        }

        /// <summary>
        /// Проверка, можно ли сейчас торговать
        /// </summary>
        public bool CanTradeNow()
        {
            if (!RestrictTradingHours) return true;

            var now = DateTime.UtcNow.AddHours (3); // МСК
            int hour = now.Hour;
            return hour >= TradingStartHour && hour < TradingEndHour;
        }

        /// <summary>
        /// Расчёт размера позиции на основе баланса и процента риска
        /// </summary>
        public decimal CalculatePositionSize(decimal balance, decimal price)
        {
            decimal riskAmount = balance * RiskPerTradePercent;
            decimal positionUsdc = Math.Clamp (riskAmount, MinTradeAmount, MaxTradeAmount);
            return positionUsdc / price;
        }

        /// <summary>
        /// Расчёт SL/TP на основе расстояния стопа
        /// StopLossPercent задаётся пользователем или вычисляется через ATR
        /// TakeProfit = StopLoss * RiskRewardRatio
        /// </summary>
        public (decimal SlPercent, decimal TpPercent) CalculateStopLossAndTakeProfit(decimal stopLossPercent)
        {
            decimal sl = Math.Max (stopLossPercent, 0.005m);  // Минимум 0.5%
            decimal tp = sl * RiskRewardRatio;
            return (sl, tp);
        }
    }
}