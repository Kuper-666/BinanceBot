using BinanceBotWpf.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace BinanceBotWpf.Services.Strategies
{
    /// <summary>
    /// Основная торговая стратегия (SMA + RSI + MACD) с мульти-таймфрейм поддержкой
    /// и Золотой архитектурой (3 эшелона ИИ)
    /// </summary>
    public class TradingStrategy : ITradingStrategy
    {
        private readonly StrategyEngine _strategyEngine = new ();
        private readonly Action<string> _logger;

        public int FastSmaPeriod { get; set; } = 9;
        public int SlowSmaPeriod { get; set; } = 21;
        public int RsiPeriod { get; set; } = 14;

        // Мульти-таймфрейм
        public string MainTimeframe { get; set; } = "1h";
        public string EntryTimeframe { get; set; } = "5m";

        // Эшелон 1: AdaptiveAgent (ML.NET волатильность)
        private AdaptiveAgent _adaptiveAgent;
        private bool _adaptiveEnabled = true;

        // Эшелон 2: SignalValidator (ONNX)
        private SignalValidator _signalValidator;
        private bool _signalValidatorEnabled = true;

        // Эшелон 3: NewsSentinel (SQLite)
        private NewsSentinel _newsSentinel;
        private bool _newsSentinelEnabled = true;

        // Фильтрация объёма
        private bool _requireVolumeConfirmation = true;
        private decimal _minVolumeRatio = 0.8m;

        // Режим сигналов для ablation гипотез: "Auto" | "TrendOnly" | "MeanReversionOnly".
        // "Auto" — входы разрешает фактический режим рынка (тренд/боковик по SMA, см. AnalyzeAsync);
        // "TrendOnly" — mean-reversion входы в боковике отключены, остаётся трендовая гипотеза;
        // "MeanReversionOnly" — входы по SMA-кроссоверу отключены, остаётся mean-reversion в боковике.
        // Режим ограничивает только входы: выходы (обратный кроссовер, подтверждённый RSI>70)
        // не блокируются ни в одном режиме, чтобы не запирать открытую позицию.
        public string SignalRegimeMode { get; set; } = "Auto";

        public TradingStrategy(Action<string> logger)
        {
            _logger = logger;
        }

        private MlModelManager _mlManager;

        public void SetMlManager(MlModelManager mlManager)
        {
            _mlManager = mlManager;
        }

        public void SetAdaptiveAgent(AdaptiveAgent agent, bool enabled = true)
        {
            _adaptiveAgent = agent;
            _adaptiveEnabled = enabled;
        }

        public void SetSignalValidator(SignalValidator validator, bool enabled = true)
        {
            _signalValidator = validator;
            _signalValidatorEnabled = enabled;
        }

        public void SetNewsSentinel(NewsSentinel sentinel, bool enabled = true)
        {
            _newsSentinel = sentinel;
            _newsSentinelEnabled = enabled;
        }

        public void SetVolumeFilter(bool requireConfirmation, decimal minRatio)
        {
            _requireVolumeConfirmation = requireConfirmation;
            _minVolumeRatio = minRatio;
        }

        /// <summary>
        /// Применить ablation-настройки из TradingSettings: флаги эшелонов
        /// (AdaptiveAgent/SignalValidator/NewsSentinel), режим сигналов и фильтр объёма.
        /// Сами объекты эшелонов по-прежнему задаются через SetAdaptiveAgent/SetSignalValidator/
        /// SetNewsSentinel; здесь переключается только их включённость, поэтому метод можно
        /// вызывать повторно при горячей перезагрузке настроек.
        /// ВАЖНО: вызывающий код обязан вызывать этот метод — сейчас TradingService читает флаги
        /// эшелонов из BotConfig один раз при старте, и переключение *Enabled в TradingSettings
        /// (UI) на стратегию само по себе не влияет.
        /// </summary>
        public void ApplySettings(TradingSettings settings)
        {
            if (settings == null)
            {
                return;
            }

            _adaptiveEnabled = settings.AdaptiveAgentEnabled;
            _signalValidatorEnabled = settings.SignalValidatorEnabled;
            _newsSentinelEnabled = settings.NewsSentinelEnabled;
            SignalRegimeMode = string.IsNullOrWhiteSpace (settings.SignalRegimeMode)
                ? "Auto"
                : settings.SignalRegimeMode.Trim ();
            SetVolumeFilter (settings.RequireVolumeConfirmation, settings.MinVolumeRatio);
        }

        /// <summary>
        /// Проверка новостного фона перед открытием позиции.
        /// Возвращает true, если торговля разрешена.
        /// </summary>
        public bool CheckNewsBeforePosition(string symbol = null)
        {
            if (!_newsSentinelEnabled || _newsSentinel == null) return true;

            bool hasHighImpact = _newsSentinel.IsHighImpactNewsActive (symbol);
            if (hasHighImpact)
            {
                _logger?.Invoke ($"⚠️ {symbol}: обнаружены высокорисковые новости — торговля приостановлена");
            }
            return !hasHighImpact;
        }

        // Публичный метод для установки логгера (если нужно обновить после создания)
        public void SetLogger(Action<string> logger)
        {
            // Поле _logger только для чтения, нельзя изменить после конструктора
            // Поэтому просто игнорируем вызов, логгер уже установлен в конструкторе
        }

        /// <summary>
        /// Анализ пары и генерация сигнала с интеграцией 3 эшелонов ИИ
        /// </summary>
        public Task<(TradeAction Action, string Reason, Dictionary<string, decimal> Indicators)>
            AnalyzeAsync(string symbol, List<BinanceKline> klines)
        {
            var result = (Action: TradeAction.Hold, Reason: "Нет сигнала", Indicators: new Dictionary<string, decimal> ());

            if (klines == null || klines.Count < SlowSmaPeriod + 5)
            {
                result.Reason = "Недостаточно данных";
                return Task.FromResult (result);
            }

            try
            {
                var closes = klines.Select (k => k.Close).ToList ();
                var highs = klines.Select (k => k.High).ToList ();
                var lows = klines.Select (k => k.Low).ToList ();
                var volumes = klines.Select (k => k.Volume).ToList ();

                // ═══════ Эшелон 1: AdaptiveAgent — анализ волатильности ═══════
                decimal adaptiveFactor = 1.0m;
                decimal adaptiveLsmaMultiplier = 1.0m;
                decimal adaptiveSlMultiplier = 1.0m;
                string regime = "Normal";

                if (_adaptiveEnabled && _adaptiveAgent != null)
                {
                    var adaptive = _adaptiveAgent.Calculate (klines);
                    adaptiveFactor = adaptive.Factor;
                    adaptiveLsmaMultiplier = adaptive.LsmaWindowMultiplier;
                    adaptiveSlMultiplier = adaptive.SlMultiplier;
                    regime = adaptive.Regime;

                    result.Indicators["adaptiveFactor"] = adaptiveFactor;
                    result.Indicators["adaptiveRegime"] = regime == "High Volatility" ? 2 : ( regime == "Low Volatility" ? 0 : 1 );
                }

                // Адаптивные периоды LSMA/SMA
                int adaptiveFastSma = Math.Max (3, (int)Math.Round (FastSmaPeriod * adaptiveLsmaMultiplier));
                int adaptiveSlowSma = Math.Max (adaptiveFastSma + 3, (int)Math.Round (SlowSmaPeriod * adaptiveLsmaMultiplier));

                // Расчёт индикаторов
                decimal currentPrice = closes.Last ();
                decimal fastSma = CalculateSma (closes, adaptiveFastSma);
                decimal slowSma = CalculateSma (closes, adaptiveSlowSma);
                decimal rsi = CalculateRsi (closes, RsiPeriod);
                decimal avgVolume = volumes.TakeLast (20).Average ();
                decimal volumeRatio = volumes.Last () / avgVolume;

                var macd = TechnicalAnalysis.MACD (closes, 12, 26, 9);
                decimal macdHist = macd.Histogram.LastOrDefault () ?? 0;
                decimal prevMacdHist = macd.Histogram.Count > 1 ? macd.Histogram[macd.Histogram.Count - 2] ?? 0 : 0;

                var bb = TechnicalAnalysis.BollingerBands (closes, 20, 2);
                decimal bbUpper = bb.Upper.LastOrDefault () ?? currentPrice;
                decimal bbLower = bb.Lower.LastOrDefault () ?? currentPrice;
                decimal bbWidth = ( bbUpper - bbLower ) / ( currentPrice + 0.0001m );

                // LSMA расчёт
                var lsmaValues = TechnicalAnalysis.LSMA (closes, Math.Max (5, (int)Math.Round (20 * adaptiveLsmaMultiplier)));
                decimal lsma = lsmaValues.LastOrDefault () ?? currentPrice;

                // Сохраняем индикаторы
                result.Indicators["price"] = currentPrice;
                result.Indicators["fastSma"] = fastSma;
                result.Indicators["slowSma"] = slowSma;
                result.Indicators["rsi"] = rsi;
                result.Indicators["volumeRatio"] = volumeRatio;
                result.Indicators["macdHist"] = macdHist;
                result.Indicators["bbWidth"] = bbWidth;
                result.Indicators["prevMacdHist"] = prevMacdHist;
                result.Indicators["bbUpper"] = bbUpper;
                result.Indicators["bbLower"] = bbLower;
                result.Indicators["lsma"] = lsma;

                // Дополнительно для ML
                var atrList = TechnicalAnalysis.ATR (highs, lows, closes, 14);
                decimal atr = atrList.LastOrDefault () ?? currentPrice * 0.02m;
                var obvList = TechnicalAnalysis.OBV (klines);
                decimal obv = obvList.LastOrDefault ();
                decimal atrPercent = currentPrice > 0 ? atr / currentPrice : 0;
                result.Indicators["atr"] = atrPercent;

                // Предсказание ML
                if (_mlManager != null)
                {
                    var riskPrediction = _mlManager.PredictRisk (fastSma, slowSma, rsi, volumeRatio, atr, macdHist, bbWidth, obv);
                    result.Indicators["aiProbability"] = (decimal)riskPrediction.Probability;

                    decimal riskVal = riskPrediction.RiskLevel == "Низкий риск" ? 1 : ( riskPrediction.RiskLevel == "Средний риск" ? 2 : 3 );
                    result.Indicators["aiRiskLevel"] = riskVal;
                }

                // ═══════ Режим рынка: тренд vs боковик ═══════
                // Раньше трендовая (SMA-кроссовер) и контртрендовая (RSI-экстрим) логики
                // срабатывали независимо: покупка при RSI<30 шла против даунтренда
                // («падающий нож»), а продажа при RSI>70 резала трендовую позицию на
                // первом импульсе. Теперь режим определяется явно по структуре SMA
                // и разрешает/запрещает контртрендовые входы:
                //   аптренд   — fastSma > slowSma и цена выше slowSma;
                //   даунтренд — fastSma < slowSma и цена ниже slowSma (подтверждённый);
                //   боковик   — всё остальное (SMA и цена не согласованы, тренд не подтверждён).
                // ADX из AdaptiveAgent здесь сознательно не используется: режим не должен
                // меняться при выключении эшелона, иначе ablation эшелонов нечистый.
                bool smaUptrend = fastSma > slowSma && currentPrice > slowSma;
                bool smaDowntrend = fastSma < slowSma && currentPrice < slowSma;
                bool sideways = !smaUptrend && !smaDowntrend;
                string marketRegime = smaUptrend ? "аптренд" : ( smaDowntrend ? "даунтренд" : "боковик" );
                decimal smaGapPercent = slowSma > 0 ? Math.Abs (fastSma - slowSma) / slowSma : 0m;
                result.Indicators["marketRegime"] = smaUptrend ? 1m : ( smaDowntrend ? -1m : 0m );
                result.Indicators["smaGapPercent"] = smaGapPercent;

                bool trendOnlyMode = string.Equals (SignalRegimeMode, "TrendOnly", StringComparison.OrdinalIgnoreCase);
                bool meanReversionOnlyMode = string.Equals (SignalRegimeMode, "MeanReversionOnly", StringComparison.OrdinalIgnoreCase);

                bool lsmaAvailable = lsma > 0 && lsma != currentPrice;
                bool lsmaDowntrend = lsmaAvailable && currentPrice < lsma;
                result.Indicators["lsmaAvailable"] = lsmaAvailable ? 1m : 0m;

                // Mean-reversion покупка (RSI<30, отскок от нижней BB) разрешена только:
                // (а) как откат в аптренде или (б) в боковике. Против подтверждённого
                // даунтренда запрещена всегда, в любом режиме SignalRegimeMode.
                bool meanReversionBuyAllowed = ( smaUptrend && !meanReversionOnlyMode )
                    || ( sideways && !trendOnlyMode );

                // Продажа по перекупленности (RSI>70, отскок от верхней BB) — это выход.
                // В аптренде одного RSI>70 мало: нужно подтверждение разворота импульса
                // (цена ниже fastSma или цена ниже LSMA), иначе позиция режется на
                // первом же импульсе тренда. В даунтренде и в боковике продажа разрешена
                // без подтверждения; в TrendOnly подтверждение требуется и в боковике.
                bool sellConfirmation = currentPrice < fastSma || lsmaDowntrend;
                bool overboughtSellAllowed = smaDowntrend || sellConfirmation
                    || ( sideways && !trendOnlyMode );

                // ═══════ Базовый сигнал от SMA ═══════
                StrategySignal baseSignal = _strategyEngine.AnalyzePairWithWallet (symbol, closes, adaptiveFastSma, adaptiveSlowSma, currentPrice);

                // Тип базового сигнала фиксируем сразу по причине StrategyEngine, а не
                // поиском "SMA" в итоговой строке: причины Hold тоже содержат "SMA".
                bool isSmaCrossover = baseSignal.Reason.Contains ("крест SMA");
                bool isEngineBbSignal = baseSignal.Reason.Contains ("BB");
                string regimeBlockedReason = null;

                if (isSmaCrossover && baseSignal.Action == TradeAction.Buy && meanReversionOnlyMode)
                {
                    // В MeanReversionOnly вход по кроссоверу отключён (выход по обратному
                    // кроссоверу не блокируется — см. комментарий у SignalRegimeMode).
                    regimeBlockedReason = $"Покупка по кроссоверу отключена режимом MeanReversionOnly ({marketRegime})";
                    baseSignal.Action = TradeAction.Hold;
                    baseSignal.Reason = regimeBlockedReason;
                    isSmaCrossover = false;
                }
                else if (isEngineBbSignal && baseSignal.Action == TradeAction.Buy && !meanReversionBuyAllowed)
                {
                    regimeBlockedReason = smaDowntrend
                        ? $"BB-покупка запрещена против даунтренда (RSI={rsi:F1})"
                        : $"BB-покупка отключена режимом {SignalRegimeMode} ({marketRegime}, RSI={rsi:F1})";
                    baseSignal.Action = TradeAction.Hold;
                    baseSignal.Reason = regimeBlockedReason;
                }
                else if (isEngineBbSignal && baseSignal.Action == TradeAction.Sell && !overboughtSellAllowed)
                {
                    regimeBlockedReason = $"BB-продажа в аптренде без подтверждения разворота (RSI={rsi:F1})";
                    baseSignal.Action = TradeAction.Hold;
                    baseSignal.Reason = regimeBlockedReason;
                }

                // ═══════ RSI extremes — только в разрешённом режимом направлении ═══════
                // RSI-экстрим не перекрывает противоположный SMA-кроссовер той же свечи:
                // свежий кроссовер — более сильное свидетельство смены тренда, чем экстрим RSI.
                bool rsiSignalFired = false;
                bool crossoverActive = isSmaCrossover && baseSignal.Action != TradeAction.Hold;

                if (rsi < 30 && meanReversionBuyAllowed && lsmaAvailable
                    && !( crossoverActive && baseSignal.Action == TradeAction.Sell ))
                {
                    // LSMA здесь — гейт достаточности данных, а не направление: направление
                    // уже отсекает режим рынка, а в боковике цена у нижней границы закономерно
                    // ниже LSMA. Раньше при !lsmaAvailable вход разрешался вообще без фильтра —
                    // теперь без LSMA RSI-покупка не срабатывает (остаются кроссовер/MACD/BB).
                    baseSignal.Action = TradeAction.Buy;
                    baseSignal.Reason = smaUptrend
                        ? $"RSI перепродан ({rsi:F1}), откат в аптренде"
                        : $"RSI перепродан ({rsi:F1}), mean-reversion в боковике";
                    rsiSignalFired = true;
                }
                else if (rsi > 70 && overboughtSellAllowed
                    && !( crossoverActive && baseSignal.Action == TradeAction.Buy ))
                {
                    // Для продажи lsmaAvailable не требуется: это выход, контртрендовый
                    // случай уже отсечён overboughtSellAllowed, а блокировать выход из-за
                    // нехватки данных для LSMA опаснее, чем разрешить его.
                    baseSignal.Action = TradeAction.Sell;
                    baseSignal.Reason = smaUptrend
                        ? $"RSI перекуплен ({rsi:F1}) + подтверждение разворота в аптренде"
                        : $"RSI перекуплен ({rsi:F1}, {marketRegime})";
                    rsiSignalFired = true;
                }
                else if (rsi < 30 && !meanReversionBuyAllowed && regimeBlockedReason == null)
                {
                    regimeBlockedReason = smaDowntrend
                        ? $"RSI-покупка запрещена против даунтренда (RSI={rsi:F1})"
                        : $"RSI-покупка отключена режимом {SignalRegimeMode} ({marketRegime}, RSI={rsi:F1})";
                }
                else if (rsi > 70 && !overboughtSellAllowed && regimeBlockedReason == null)
                {
                    regimeBlockedReason = $"RSI-продажа без подтверждения разворота ({marketRegime}, RSI={rsi:F1})";
                }

                // ═══════ MACD / BB — если нет ни SMA, ни RSI сигнала ═══════
                // Те же режимные гейты, что и выше: иначе заблокированная BB/RSI-покупка
                // тут же сработала бы повторно как вторичный сигнал.
                if (!rsiSignalFired && baseSignal.Action == TradeAction.Hold)
                {
                    // MACD histogram reversal (порог относительно цены: 0.01%)
                    decimal macdThreshold = currentPrice * 0.0001m;
                    if (macdHist > macdThreshold && prevMacdHist <= 0 && rsi < 45
                        && ( !smaDowntrend || currentPrice > fastSma ) && !meanReversionOnlyMode)
                    {
                        // MACD-покупка — трендовый вход. В даунтренде разрешена только если
                        // краткосрочная структура уже развернулась (цена выше fastSma):
                        // пересечение MACD вверх + цена над fastSma — подтверждённый разворот,
                        // в отличие от голого RSI-экстрима, который против даунтренда запрещён.
                        // В MeanReversionOnly отключена вместе с кроссовером.
                        baseSignal.Action = TradeAction.Buy;
                        baseSignal.Reason = $"MACD пересечение вверх (гист={macdHist:F4}) + RSI={rsi:F1}";
                    }
                    else if (macdHist < -macdThreshold && prevMacdHist >= 0 && rsi > 55)
                    {
                        // MACD-продажа разрешена и в аптренде: пересечение гистограммы вниз
                        // само является подтверждением разворота импульса (выход, не вход).
                        baseSignal.Action = TradeAction.Sell;
                        baseSignal.Reason = $"MACD пересечение вниз (гист={macdHist:F4}) + RSI={rsi:F1}";
                    }
                    // BB bounce (ужесточённые пороги — ближе к полосе)
                    else if (currentPrice <= bbLower * 1.002m && rsi < 35 && meanReversionBuyAllowed)
                    {
                        baseSignal.Action = TradeAction.Buy;
                        baseSignal.Reason = $"BB отскок от нижней + RSI={rsi:F1} ({marketRegime})";
                    }
                    else if (currentPrice >= bbUpper * 0.998m && rsi > 65 && overboughtSellAllowed)
                    {
                        baseSignal.Action = TradeAction.Sell;
                        baseSignal.Reason = $"BB отскок от верхней + RSI={rsi:F1} ({marketRegime})";
                    }
                    else if (regimeBlockedReason != null)
                    {
                        // Сигнал был, но его запретил режим рынка — причина важнее
                        // общей строки "нет сигнала" для разбора ablation в логах.
                        baseSignal.Reason = regimeBlockedReason;
                    }
                    // SMA trend direction (без сигнала — только для логов)
                    else if (fastSma > slowSma)
                    {
                        baseSignal.Reason = $"Нет сигнала (SMA uptrend F:{fastSma:F2} > S:{slowSma:F2})";
                    }
                    else if (fastSma < slowSma)
                    {
                        baseSignal.Reason = $"Нет сигнала (SMA downtrend F:{fastSma:F2} < S:{slowSma:F2})";
                    }
                }

                // SMA crossover — пропускаем напрямую (достаточно надёжный сигнал).
                // isSmaCrossover определён выше по исходной причине StrategyEngine.
                // Если RSI-экстрим совпал по направлению с кроссовером, сигнал идёт
                // этой веткой и проходит объёмный фильтр; противоположный кроссовер
                // RSI-экстрим не перекрывает (см. crossoverActive выше).
                if (isSmaCrossover && baseSignal.Action != TradeAction.Hold)
                {
                    bool volumeOk = !_requireVolumeConfirmation || volumeRatio >= _minVolumeRatio;
                    if (volumeOk)
                    {
                        result.Action = baseSignal.Action;
                        result.Reason = baseSignal.Reason;
                    }
                    else
                    {
                        result.Action = TradeAction.Hold;
                        result.Reason = $"SMA {baseSignal.Action} заблокирован: объём {volumeRatio:F1}x < {_minVolumeRatio}x";
                    }
                }
                // RSI priority signal — bypass secondary confirmation
                else if (rsiSignalFired)
                {
                    result.Action = baseSignal.Action;
                    result.Reason = baseSignal.Reason;
                }
                // Secondary signals (RSI, MACD, BB) — требуем 2/3 подтверждения
                else if (baseSignal.Action != TradeAction.Hold)
                {
                    bool bbConfirmBuy = currentPrice <= bbLower * 1.005m;
                    bool macdConfirmBuy = macdHist > prevMacdHist;
                    bool rsiConfirmBuy = rsi < 40;

                    bool bbConfirmSell = currentPrice >= bbUpper * 0.995m;
                    bool macdConfirmSell = macdHist < prevMacdHist;
                    bool rsiConfirmSell = rsi > 60;

                    int confirmBuy = ( bbConfirmBuy ? 1 : 0 ) + ( macdConfirmBuy ? 1 : 0 ) + ( rsiConfirmBuy ? 1 : 0 );
                    int confirmSell = ( bbConfirmSell ? 1 : 0 ) + ( macdConfirmSell ? 1 : 0 ) + ( rsiConfirmSell ? 1 : 0 );

                    bool volumeOk = !_requireVolumeConfirmation || volumeRatio >= _minVolumeRatio;

                    if (baseSignal.Action == TradeAction.Buy && confirmBuy >= 2 && volumeOk)
                    {
                        result.Action = TradeAction.Buy;
                        result.Reason = $"{baseSignal.Reason} + {confirmBuy}/3";
                    }
                    else if (baseSignal.Action == TradeAction.Sell && confirmSell >= 2 && volumeOk)
                    {
                        result.Action = TradeAction.Sell;
                        result.Reason = $"{baseSignal.Reason} + {confirmSell}/3";
                    }
                    else
                    {
                        result.Action = TradeAction.Hold;
                        result.Reason = $"{baseSignal.Action} без подтверждения (B:{confirmBuy}/3 S:{confirmSell}/3, vol={volumeRatio:F1}x)";
                    }
                }
                else
                {
                    result.Action = TradeAction.Hold;
                    result.Reason = baseSignal.Reason;
                }

                // ═══════ Эшелон 2: SignalValidator — валидация сигнала ═══════
                if (result.Action != TradeAction.Hold && _signalValidatorEnabled && _signalValidator != null)
                {
                    var validation = _signalValidator.Validate (new SignalValidationInput
                    {
                        Price = (float)currentPrice,
                        Rsi = (float)rsi,
                        MacdHistogram = (float)macdHist,
                        BbWidth = (float)bbWidth,
                        AtrPercent = (float)atrPercent,
                        VolumeRatio = (float)volumeRatio,
                        SmaFast = (float)fastSma,
                        SmaSlow = (float)slowSma,
                        SignalDirection = result.Action == TradeAction.Buy ? 1f : -1f
                    });

                    result.Indicators["validationConfidence"] = (decimal)validation.Confidence;
                    result.Indicators["validationRiskFlag"] = validation.RiskFlag ? 1 : 0;

                    if (!validation.IsValid)
                    {
                        result.Action = TradeAction.Hold;
                        result.Reason = $"Заблокировано валидатором (уверенность={validation.Confidence:P0}, риск={validation.RiskFlag})";
                    }
                    else if (validation.RiskFlag)
                    {
                        adaptiveSlMultiplier *= 1.3m;
                        _logger?.Invoke ($"⚠️ {symbol}: валидатор — повышенный риск, SL увеличен на 30%");
                    }
                }

                // Адаптивный стоп-лосс
                if (result.Action != TradeAction.Hold && adaptiveSlMultiplier > 1.0m)
                {
                    result.Indicators["adaptiveSlMultiplier"] = adaptiveSlMultiplier;
                }

                _logger?.Invoke ($"📊 {symbol}: {result.Reason} (RSI={rsi:F1}, MACD={macdHist:F4}, LSMA={lsma:F2}, рынок={marketRegime}, волатильность={regime})");
            }
            catch (Exception ex)
            {
                _logger?.Invoke ($"❌ Ошибка анализа {symbol}: {ex.Message}");
                result.Reason = $"Ошибка: {ex.Message}";
            }

            return Task.FromResult (result);
        }

        /// <summary>
        /// Проверка подтверждения сигнала на мелком таймфрейме.
        /// Вызывается после генерации сигнала на основном TF.
        /// </summary>
        public bool CheckEntryConfirmation(List<BinanceKline> entryKlines, TradeAction signal)
        {
            if (entryKlines == null || entryKlines.Count < 20) return false;

            var closes = entryKlines.Select (k => k.Close).ToList ();
            decimal rsi = CalculateRsi (closes, 14);
            decimal currentPrice = closes.Last ();
            var bb = TechnicalAnalysis.BollingerBands (closes, 20, 2);
            decimal bbLower = bb.Lower.LastOrDefault () ?? currentPrice;
            decimal bbUpper = bb.Upper.LastOrDefault () ?? currentPrice;

            if (signal == TradeAction.Buy)
            {
                return rsi < 60 && currentPrice < bbUpper;
            }
            else if (signal == TradeAction.Sell)
            {
                return rsi > 40 && currentPrice > bbLower;
            }

            return false;
        }

        private decimal CalculateSma(List<decimal> data, int period)
        {
            if (data.Count < period) return 0;
            return data.Skip (data.Count - period).Average ();
        }

        private decimal CalculateRsi(List<decimal> closes, int period)
        {
            var rsiValues = TechnicalAnalysis.RSI (closes, period);
            return rsiValues.LastOrDefault () ?? 50;
        }
    }
}