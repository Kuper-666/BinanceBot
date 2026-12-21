using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace BacktestRunner
{
    class Program
    {
        static readonly HttpClient Http = new () { Timeout = TimeSpan.FromSeconds (30) };

        // ═══════════════════════════════════════════════════
        //  ЧЕСТНЫЕ ДОПУЩЕНИЯ БЭКТЕСТА (см. strategy-review, раздел 4)
        // ═══════════════════════════════════════════════════
        // Комиссия спота Binance (taker) — 0.1% за сделку в каждую сторону.
        const decimal SpotTakerCommissionRate = 0.001m;
        // Скидка 25% при оплате комиссии в BNB: 0.075%. Включается флагом --bnb-discount.
        const decimal SpotTakerCommissionRateWithBnbDiscount = 0.00075m;
        // Проскальзывание по умолчанию 0.05% в каждую сторону (--slippage-rate=).
        const decimal DefaultSlippageRate = 0.0005m;
        // Размер позиции как в живой торговле: бюджет убытка 1% баланса,
        // нотионал = бюджет / дистанция стопа, кап нотионала 25% баланса
        // (TradingSettings.MaxPositionPercent), ниже MIN_NOTIONAL сделка пропускается,
        // а НЕ поднимается до минимума.
        const decimal DefaultRiskFraction = 0.01m;
        const decimal DefaultMaxNotionalFraction = 0.25m;
        const decimal DefaultMinNotional = 6m;
        // Параметры по умолчанию = живые настройки TradingSettings.cs:
        // FastSmaPeriod=13, SlowSmaPeriod=34, StopLossPercent=0.01, TakeProfitPercent=0.02.
        const int DefaultFastSmaPeriod = 13;
        const int DefaultSlowSmaPeriod = 34;
        const decimal DefaultStopLossFraction = 0.01m;
        const decimal DefaultTakeProfitFraction = 0.02m;
        // Profit factor при нулевых убытках и положительной прибыли не бесконечен
        // в отчёте, а capped этим значением; деньги видны в GrossProfit/GrossLoss.
        const decimal ProfitFactorCapWhenNoLosses = 999m;

        static async Task Main (string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;

            string[] pairs = { "BTCUSDT", "ETHUSDT", "BNBUSDT", "SOLUSDT", "XRPUSDT" };
            string interval = "1h";
            int candles = 2200;
            decimal capital = 1000m;
            bool runSweep = true;
            BacktestOptions options = new BacktestOptions ();

            foreach (string arg in args)
            {
                if (arg == "--help" || arg == "-h")
                {
                    PrintUsage ();
                    return;
                }
                else if (arg.StartsWith ("--pairs="))
                {
                    pairs = arg.Substring ("--pairs=".Length).Split (',');
                }
                else if (arg.StartsWith ("--interval="))
                {
                    interval = arg.Substring ("--interval=".Length);
                }
                else if (arg.StartsWith ("--candles=") && int.TryParse (arg.Substring ("--candles=".Length), out int c))
                {
                    candles = c;
                }
                else if (TryParseDecimalArg (arg, "--capital=", out decimal cap))
                {
                    capital = cap;
                }
                else if (arg == "--bnb-discount")
                {
                    options.CommissionRate = SpotTakerCommissionRateWithBnbDiscount;
                }
                else if (TryParseDecimalArg (arg, "--commission-rate=", out decimal commissionRate))
                {
                    options.CommissionRate = commissionRate;
                }
                else if (TryParseDecimalArg (arg, "--slippage-rate=", out decimal slippageRate))
                {
                    options.SlippageRate = slippageRate;
                }
                else if (TryParseDecimalArg (arg, "--risk-fraction=", out decimal riskFraction))
                {
                    options.RiskFraction = riskFraction;
                }
                else if (TryParseDecimalArg (arg, "--max-notional-fraction=", out decimal maxNotionalFraction))
                {
                    options.MaxNotionalFraction = maxNotionalFraction;
                }
                else if (TryParseDecimalArg (arg, "--min-notional=", out decimal minNotional))
                {
                    options.MinNotional = minNotional;
                }
                else if (arg.StartsWith ("--fast-sma=") && int.TryParse (arg.Substring ("--fast-sma=".Length), out int fastSma))
                {
                    options.FastSmaPeriod = fastSma;
                }
                else if (arg.StartsWith ("--slow-sma=") && int.TryParse (arg.Substring ("--slow-sma=".Length), out int slowSma))
                {
                    options.SlowSmaPeriod = slowSma;
                }
                else if (TryParseDecimalArg (arg, "--stop-loss=", out decimal stopLoss))
                {
                    options.StopLossFraction = stopLoss;
                }
                else if (TryParseDecimalArg (arg, "--take-profit=", out decimal takeProfit))
                {
                    options.TakeProfitFraction = takeProfit;
                }
                else if (arg == "--no-adaptive")
                {
                    options.UseAdaptive = false;
                }
                else if (arg == "--no-validator")
                {
                    options.UseValidator = false;
                }
                else if (arg == "--no-lsma")
                {
                    options.UseLsma = false;
                }
                else if (arg == "--no-news")
                {
                    options.NewsRequested = false;
                }
                else if (arg == "--no-sweep")
                {
                    runSweep = false;
                }
                else
                {
                    Console.WriteLine ($"❌ Неизвестный или некорректный аргумент: {arg}");
                    PrintUsage ();
                    return;
                }
            }

            if (!ValidateOptions (options, capital, candles))
            {
                return;
            }

            options.BarsPerYear = BarsPerYear (interval);

            Console.WriteLine ("════════════════════════════════════════════════════════════════");
            Console.WriteLine ("  БЭКТЕСТИНГ: Базовая стратегия vs Золотая архитектура (3 мес.)");
            Console.WriteLine ("════════════════════════════════════════════════════════════════");
            PrintAssumptions (options, interval);
            Console.WriteLine ();

            List<BacktestResult> allBasicResults = new List<BacktestResult> ();
            List<BacktestResult> allEnhancedResults = new List<BacktestResult> ();
            List<BacktestResult> allSignalsResults = new List<BacktestResult> ();
            List<(string Pair, string Strategy, List<decimal> Curve)> allCurves = new List<(string, string, List<decimal>)> ();
            List<Dictionary<string, object>> perPairReport = new List<Dictionary<string, object>> ();
            Dictionary<string, List<Kline>> allData = new Dictionary<string, List<Kline>> ();

            foreach (string pair in pairs)
            {
                Console.Write ($"📥 Загрузка {pair}... ");
                List<Kline> klines = await DownloadKlinesAsync (pair, interval, candles);

                if (klines.Count < 200)
                {
                    Console.WriteLine ($"{klines.Count} свечей — мало данных, пропуск");
                    continue;
                }

                allData[pair] = klines;
                Console.WriteLine ($"{klines.Count} свечей ({klines.First ().OpenTime:dd.MM} – {klines.Last ().OpenTime:dd.MM.yyyy})");

                BacktestResult basicResult = RunBasicSmaStrategy (klines, capital, options);
                BacktestResult enhancedResult = RunEnhancedStrategy (klines, capital, options);
                BacktestResult allSignalsResult = RunAllSignalsStrategy (klines, capital, options);

                allBasicResults.Add (basicResult);
                allEnhancedResults.Add (enhancedResult);
                allSignalsResults.Add (allSignalsResult);
                allCurves.Add ((pair, "basic", basicResult.EquityCurve));
                allCurves.Add ((pair, "enhanced", enhancedResult.EquityCurve));
                allCurves.Add ((pair, "all_signals", allSignalsResult.EquityCurve));
                perPairReport.Add (new Dictionary<string, object>
                {
                    { "pair", pair },
                    { "buyAndHoldReturn", basicResult.BuyAndHoldReturn },
                    { "basic", ResultJson (basicResult) },
                    { "enhanced", ResultJson (enhancedResult) },
                    { "allSignals", ResultJson (allSignalsResult) }
                });

                Console.WriteLine ($"  Базовая:  доходность={basicResult.TotalReturn,7:F2}%  winRate={basicResult.WinRate,5:F1}%  сделок={basicResult.TotalTrades,3}  maxDD={basicResult.MaxDrawdown,5:F2}%  Sharpe={basicResult.SharpeRatio,5:F2}  PF={basicResult.ProfitFactor,5:F2}  комиссии={basicResult.TotalFees,6:F2}  пропущено<MIN_NOTIONAL={basicResult.SkippedMinNotional}");
                Console.WriteLine ($"  Улучш.:   доходность={enhancedResult.TotalReturn,7:F2}%  winRate={enhancedResult.WinRate,5:F1}%  сделок={enhancedResult.TotalTrades,3}  maxDD={enhancedResult.MaxDrawdown,5:F2}%  Sharpe={enhancedResult.SharpeRatio,5:F2}  PF={enhancedResult.ProfitFactor,5:F2}  комиссии={enhancedResult.TotalFees,6:F2}  пропущено<MIN_NOTIONAL={enhancedResult.SkippedMinNotional}");
                Console.WriteLine ($"  Все信号:  доходность={allSignalsResult.TotalReturn,7:F2}%  winRate={allSignalsResult.WinRate,5:F1}%  сделок={allSignalsResult.TotalTrades,3}  maxDD={allSignalsResult.MaxDrawdown,5:F2}%  Sharpe={allSignalsResult.SharpeRatio,5:F2}  PF={allSignalsResult.ProfitFactor,5:F2}  комиссии={allSignalsResult.TotalFees,6:F2}  пропущено<MIN_NOTIONAL={allSignalsResult.SkippedMinNotional}");
                Console.WriteLine ($"  Buy&Hold: доходность={basicResult.BuyAndHoldReturn,7:F2}%  (вся сумма в активе, с комиссией и проскальзыванием)");
                Console.WriteLine ();
            }

            if (allBasicResults.Count == 0)
            {
                Console.WriteLine ("❌ Нет данных для бэктеста");
                return;
            }

            Console.WriteLine ("════════════════════════════════════════════════════════════════");
            Console.WriteLine ("  АГРЕГИРОВАННЫЕ РЕЗУЛЬТАТЫ (средние по всем парам)");
            Console.WriteLine ("════════════════════════════════════════════════════════════════");
            Console.WriteLine ();
            PrintAggregated ("Базовая SMA+RSI", allBasicResults);
            PrintAggregated ("Золотая архитектура (LSMA+Adaptive+Validator)", allEnhancedResults);
            PrintAggregated ("Все сигналы (RSI+MACD+BB+SMA)", allSignalsResults);

            Console.WriteLine ();
            Console.WriteLine ("════════════════════════════════════════════════════════════════");
            Console.WriteLine ("  СРАВНЕНИЕ");
            Console.WriteLine ("════════════════════════════════════════════════════════════════");

            decimal basicAvg = allBasicResults.Average (r => r.TotalReturn);
            decimal enhancedAvg = allEnhancedResults.Average (r => r.TotalReturn);
            decimal signalsAvg = allSignalsResults.Average (r => r.TotalReturn);
            decimal buyHoldAvg = allBasicResults.Average (r => r.BuyAndHoldReturn);
            decimal basicWinRate = allBasicResults.Average (r => r.WinRate);
            decimal enhancedWinRate = allEnhancedResults.Average (r => r.WinRate);
            decimal signalsWinRate = allSignalsResults.Average (r => r.WinRate);
            decimal basicDD = allBasicResults.Average (r => r.MaxDrawdown);
            decimal enhancedDD = allEnhancedResults.Average (r => r.MaxDrawdown);
            decimal signalsDD = allSignalsResults.Average (r => r.MaxDrawdown);

            Console.WriteLine ($"  Доходность:    {basicAvg,7:F2}% → {enhancedAvg,7:F2}% → {signalsAvg,7:F2}%");
            Console.WriteLine ($"  Buy&Hold:      {buyHoldAvg,7:F2}% (среднее по парам, бенчмарк)");
            Console.WriteLine ($"  Win Rate:       {basicWinRate,6:F1}% → {enhancedWinRate,6:F1}% → {signalsWinRate,6:F1}%");
            Console.WriteLine ($"  Max Drawdown:   {basicDD,6:F2}% → {enhancedDD,6:F2}% → {signalsDD,6:F2}%");

            int pairsImproved = 0;
            for (int i = 0; i < allBasicResults.Count; i++)
            {
                if (allEnhancedResults[i].TotalReturn > allBasicResults[i].TotalReturn)
                {
                    pairsImproved++;
                }
            }
            int pairsSignalsBetter = 0;
            for (int i = 0; i < allBasicResults.Count; i++)
            {
                if (allSignalsResults[i].TotalReturn > allBasicResults[i].TotalReturn)
                {
                    pairsSignalsBetter++;
                }
            }
            Console.WriteLine ($"  Улучш vs базовая:   {pairsImproved}/{allBasicResults.Count} пар");
            Console.WriteLine ($"  Все信号 vs базовая: {pairsSignalsBetter}/{allBasicResults.Count} пар");
            Console.WriteLine ();

            // ═══ Equity Curve CSV Export ═══
            string csvPath = Path.Combine (AppContext.BaseDirectory, "..", "..", "..", "..", "backtest_results.csv");
            using (StreamWriter writer = new StreamWriter (csvPath))
            {
                writer.WriteLine ("pair,strategy,equity_value");
                foreach ((string Pair, string Strategy, List<decimal> Curve) entry in allCurves)
                {
                    foreach (decimal value in entry.Curve)
                    {
                        writer.WriteLine ($"{entry.Pair},{entry.Strategy},{value.ToString (CultureInfo.InvariantCulture)}");
                    }
                }
            }
            Console.WriteLine ($"📁 Equity curves saved to: {Path.GetFullPath (csvPath)}");
            Console.WriteLine ();

            // ═══ JSON Report ═══
            Dictionary<string, object> report = new Dictionary<string, object>
            {
                { "timestamp", DateTime.UtcNow.ToString ("o") },
                { "pairs", pairs },
                { "interval", interval },
                { "candles", candles },
                { "capital", capital },
                { "assumptions", AssumptionsJson (options, interval) },
                { "basic", PrintAggregatedJson ("Basic SMA+RSI", allBasicResults) },
                { "enhanced", PrintAggregatedJson ("Golden Architecture", allEnhancedResults) },
                { "allSignals", PrintAggregatedJson ("All Signals", allSignalsResults) },
                { "perPair", perPairReport },
                { "comparison", new Dictionary<string, object>
                    {
                        { "returnDelta", enhancedAvg - basicAvg },
                        { "winRateDelta", enhancedWinRate - basicWinRate },
                        { "drawdownDelta", enhancedDD - basicDD },
                        { "avgBuyAndHoldReturn", buyHoldAvg },
                        { "pairsImproved", pairsImproved },
                        { "totalPairs", allBasicResults.Count }
                    }
                }
            };
            string jsonPath = Path.Combine (AppContext.BaseDirectory, "..", "..", "..", "..", "backtest_report.json");
            await File.WriteAllTextAsync (jsonPath, JsonSerializer.Serialize (report, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine ($"📋 JSON report saved to: {Path.GetFullPath (jsonPath)}");
            Console.WriteLine ();

            // ═══ Parameter sweep (на тех же данных, что и основной прогон) ═══
            if (runSweep)
            {
                await RunParameterSweep (allData, capital, options);
            }
        }

        static bool TryParseDecimalArg (string arg, string prefix, out decimal value)
        {
            value = 0m;
            if (!arg.StartsWith (prefix))
            {
                return false;
            }
            return decimal.TryParse (arg.Substring (prefix.Length), NumberStyles.Any, CultureInfo.InvariantCulture, out value);
        }

        static bool ValidateOptions (BacktestOptions options, decimal capital, int candles)
        {
            if (capital <= 0m || candles < 200)
            {
                Console.WriteLine ("❌ --capital должен быть > 0, --candles >= 200");
                return false;
            }
            if (options.CommissionRate < 0m || options.CommissionRate >= 0.05m
                || options.SlippageRate < 0m || options.SlippageRate >= 0.05m)
            {
                Console.WriteLine ("❌ --commission-rate и --slippage-rate задаются долей (0.001 = 0.1%) и должны быть в [0, 0.05)");
                return false;
            }
            if (options.RiskFraction <= 0m || options.RiskFraction > 0.5m
                || options.MaxNotionalFraction <= 0m || options.MaxNotionalFraction > 1m
                || options.MinNotional < 0m)
            {
                Console.WriteLine ("❌ --risk-fraction в (0, 0.5], --max-notional-fraction в (0, 1], --min-notional >= 0");
                return false;
            }
            if (options.FastSmaPeriod < 2 || options.SlowSmaPeriod <= options.FastSmaPeriod
                || options.StopLossFraction <= 0m || options.StopLossFraction >= 0.5m
                || options.TakeProfitFraction <= 0m || options.TakeProfitFraction >= 2m)
            {
                Console.WriteLine ("❌ Нужны 2 <= --fast-sma < --slow-sma, --stop-loss в (0, 0.5), --take-profit в (0, 2); SL/TP задаются долей (0.01 = 1%)");
                return false;
            }
            return true;
        }

        static void PrintUsage ()
        {
            Console.WriteLine ("Использование: BacktestRunner [опции]");
            Console.WriteLine ("  --pairs=BTCUSDT,ETHUSDT      пары (по умолчанию BTC/ETH/BNB/SOL/XRP к USDT)");
            Console.WriteLine ("  --interval=1h                таймфрейм свечей");
            Console.WriteLine ("  --candles=2200               число свечей");
            Console.WriteLine ("  --capital=1000               стартовый капитал на пару");
            Console.WriteLine ("  --bnb-discount               комиссия 0.075% вместо спотовых 0.1%");
            Console.WriteLine ("  --commission-rate=0.001      комиссия долей (0.001 = 0.1%)");
            Console.WriteLine ("  --slippage-rate=0.0005       проскальзывание долей (0.0005 = 0.05%)");
            Console.WriteLine ("  --risk-fraction=0.01         бюджет убытка на сделку, доля баланса");
            Console.WriteLine ("  --max-notional-fraction=0.25 кап нотионала, доля баланса");
            Console.WriteLine ("  --min-notional=6             MIN_NOTIONAL; ниже сделка пропускается");
            Console.WriteLine ("  --fast-sma=13 --slow-sma=34  периоды SMA (как в TradingSettings)");
            Console.WriteLine ("  --stop-loss=0.01             стоп долей (0.01 = 1%)");
            Console.WriteLine ("  --take-profit=0.02           тейк долей (0.02 = 2%)");
            Console.WriteLine ("  --no-adaptive                ablation: выключить AdaptiveAgent (enhanced)");
            Console.WriteLine ("  --no-validator               ablation: выключить Validator (enhanced)");
            Console.WriteLine ("  --no-lsma                    ablation: выключить LSMA-фильтр");
            Console.WriteLine ("  --no-news                    ablation: NewsSentinel (в бэктесте не эмулируется, см. ниже)");
            Console.WriteLine ("  --no-sweep                   не запускать подбор порогов в конце");
        }

        static void PrintAssumptions (BacktestOptions options, string interval)
        {
            Console.WriteLine ($"  Допущения: комиссия={options.CommissionRate * 100m:F3}%/сторона, проскальзывание={options.SlippageRate * 100m:F3}%/сторона, интервал={interval}");
            Console.WriteLine ("  Сигнал по закрытой свече i, исполнение по open свечи i+1; SL/TP по high/low внутри свечи, при обоих — приоритет стопа.");
            Console.WriteLine ($"  SMA {options.FastSmaPeriod}/{options.SlowSmaPeriod}, SL={options.StopLossFraction * 100m:F2}%, TP={options.TakeProfitFraction * 100m:F2}% (TradingSettings); сайзинг: риск {options.RiskFraction * 100m:F2}% баланса / дистанция стопа, кап нотионала {options.MaxNotionalFraction * 100m:F0}% баланса, MIN_NOTIONAL={options.MinNotional} (ниже — пропуск сделки).");
            Console.WriteLine ($"  Эшелоны enhanced: Adaptive={(options.UseAdaptive ? "вкл" : "ВЫКЛ")}, Validator={(options.UseValidator ? "вкл" : "ВЫКЛ")}, LSMA={(options.UseLsma ? "вкл" : "ВЫКЛ")}.");
            Console.WriteLine ("  ⚠️ NewsSentinel в бэктесте НЕ эмулируется (нет исторических новостей): --no-news ничего не меняет, живой результат может отличаться.");
            Console.WriteLine ("  ⚠️ Validator эмулируется упрощённо (risk-flag: объём/ATR/RSI), а не живой SignalValidator с confidence; Adaptive — приближение живой логики, SL/TP фиксируются на входе.");
            Console.WriteLine ($"  Sharpe: доходности по свечам equity curve, годовизация sqrt({options.BarsPerYear:F0}) баров/год, безрисковая ставка 0. PF — по деньгам, maxDD — по equity curve (mark-to-market по close).");
        }

        static Dictionary<string, object> AssumptionsJson (BacktestOptions options, string interval)
        {
            return new Dictionary<string, object>
            {
                { "interval", interval },
                { "commissionRate", options.CommissionRate },
                { "slippageRate", options.SlippageRate },
                { "execution", "signal on closed candle i, fill at open of candle i+1 with slippage" },
                { "stopTake", "intrabar high/low, stop priority when both hit, exit at stop/take price (or gap open) with slippage and commission" },
                { "fastSmaPeriod", options.FastSmaPeriod },
                { "slowSmaPeriod", options.SlowSmaPeriod },
                { "stopLossFraction", options.StopLossFraction },
                { "takeProfitFraction", options.TakeProfitFraction },
                { "riskFraction", options.RiskFraction },
                { "maxNotionalFraction", options.MaxNotionalFraction },
                { "minNotional", options.MinNotional },
                { "adaptiveEmulated", options.UseAdaptive },
                { "validatorEmulated", options.UseValidator },
                { "validatorNote", "simplified risk-flag emulation, not live SignalValidator confidence" },
                { "lsmaEmulated", options.UseLsma },
                { "newsEmulated", false },
                { "newsNote", "NewsSentinel is not emulated: no historical news data; --no-news is a no-op" },
                { "sharpeBarsPerYear", options.BarsPerYear },
                { "profitFactor", "money-based: gross profit / gross loss" },
                { "maxDrawdown", "from mark-to-market equity curve (close)" }
            };
        }

        static void PrintAggregated (string label, List<BacktestResult> results)
        {
            decimal avgReturn = results.Average (r => r.TotalReturn);
            decimal avgWinRate = results.Average (r => r.WinRate);
            int totalTrades = results.Sum (r => r.TotalTrades);
            int totalWins = results.Sum (r => r.WinningTrades);
            decimal avgDD = results.Average (r => r.MaxDrawdown);
            decimal avgSharpe = results.Average (r => r.SharpeRatio);
            decimal avgPF = results.Where (r => r.ProfitFactor > 0).DefaultIfEmpty (new BacktestResult () { ProfitFactor = 0 }).Average (r => r.ProfitFactor);
            decimal pooledPF = PooledProfitFactor (results);
            decimal avgBuyHold = results.Average (r => r.BuyAndHoldReturn);
            decimal totalFees = results.Sum (r => r.TotalFees);
            int totalSkipped = results.Sum (r => r.SkippedMinNotional);
            decimal avgMaxWinStreak = results.Average (r => (decimal)r.MaxWinStreak);
            decimal avgMaxLoseStreak = results.Average (r => (decimal)r.MaxLoseStreak);
            decimal avgTradeBars = results.Average (r => r.AvgTradeBars);
            // Calmar со знаком: при отрицательной доходности он отрицателен,
            // а не «положителен» от усреднения модулей, как раньше.
            decimal calmar = avgDD > 0 ? avgReturn / avgDD : 0;

            Console.WriteLine ($"  [{label}]");
            Console.WriteLine ($"    Средняя доходность:  {avgReturn,7:F2}%");
            Console.WriteLine ($"    Средний Buy&Hold:    {avgBuyHold,7:F2}%");
            Console.WriteLine ($"    Средний win rate:    {avgWinRate,5:F1}%");
            Console.WriteLine ($"    Всего сделок:        {totalTrades}");
            Console.WriteLine ($"    Прибыльных:          {totalWins}");
            Console.WriteLine ($"    Средний Max DD:      {avgDD,5:F2}%");
            Console.WriteLine ($"    Средний Sharpe:      {avgSharpe,5:F2}");
            Console.WriteLine ($"    Средний Calmar:      {calmar,5:F2}");
            Console.WriteLine ($"    Средний PF:          {avgPF,5:F2}");
            Console.WriteLine ($"    Суммарный PF (pooled, по деньгам): {pooledPF,5:F2}");
            Console.WriteLine ($"    Всего комиссий:      {totalFees:F2}");
            Console.WriteLine ($"    Пропущено < MIN_NOTIONAL: {totalSkipped}");
            Console.WriteLine ($"    Средний Max Win Streak:  {avgMaxWinStreak:F1}");
            Console.WriteLine ($"    Средний Max Lose Streak: {avgMaxLoseStreak:F1}");
            Console.WriteLine ($"    Средняя длительность:    {avgTradeBars:F1} баров");
            Console.WriteLine ();
        }

        static decimal PooledProfitFactor (List<BacktestResult> results)
        {
            decimal grossProfit = results.Sum (r => r.GrossProfit);
            decimal grossLoss = results.Sum (r => r.GrossLoss);
            if (grossLoss > 0m)
            {
                return grossProfit / grossLoss;
            }
            return grossProfit > 0m ? ProfitFactorCapWhenNoLosses : 0m;
        }

        static Dictionary<string, object> PrintAggregatedJson (string label, List<BacktestResult> results)
        {
            decimal avgReturn = results.Average (r => r.TotalReturn);
            decimal avgDD = results.Average (r => r.MaxDrawdown);
            return new Dictionary<string, object>
            {
                { "label", label },
                { "avgReturn", avgReturn },
                { "avgBuyAndHoldReturn", results.Average (r => r.BuyAndHoldReturn) },
                { "avgWinRate", results.Average (r => r.WinRate) },
                { "totalTrades", results.Sum (r => r.TotalTrades) },
                { "totalWins", results.Sum (r => r.WinningTrades) },
                { "avgMaxDrawdown", avgDD },
                { "avgSharpe", results.Average (r => r.SharpeRatio) },
                { "avgCalmar", avgDD > 0m ? avgReturn / avgDD : 0m },
                { "avgProfitFactor", results.Where (r => r.ProfitFactor > 0).DefaultIfEmpty (new BacktestResult () { ProfitFactor = 0 }).Average (r => r.ProfitFactor) },
                { "pooledProfitFactor", PooledProfitFactor (results) },
                { "totalGrossProfit", results.Sum (r => r.GrossProfit) },
                { "totalGrossLoss", results.Sum (r => r.GrossLoss) },
                { "totalFees", results.Sum (r => r.TotalFees) },
                { "totalSkippedMinNotional", results.Sum (r => r.SkippedMinNotional) },
                { "avgMaxWinStreak", results.Average (r => (decimal)r.MaxWinStreak) },
                { "avgMaxLoseStreak", results.Average (r => (decimal)r.MaxLoseStreak) },
                { "avgTradeBars", results.Average (r => r.AvgTradeBars) }
            };
        }

        static Dictionary<string, object> ResultJson (BacktestResult result)
        {
            return new Dictionary<string, object>
            {
                { "totalReturn", result.TotalReturn },
                { "buyAndHoldReturn", result.BuyAndHoldReturn },
                { "finalEquity", result.FinalEquity },
                { "winRate", result.WinRate },
                { "totalTrades", result.TotalTrades },
                { "winningTrades", result.WinningTrades },
                { "losingTrades", result.LosingTrades },
                { "maxDrawdown", result.MaxDrawdown },
                { "sharpeRatio", result.SharpeRatio },
                { "profitFactor", result.ProfitFactor },
                { "grossProfit", result.GrossProfit },
                { "grossLoss", result.GrossLoss },
                { "totalFees", result.TotalFees },
                { "skippedMinNotional", result.SkippedMinNotional },
                { "maxWinStreak", result.MaxWinStreak },
                { "maxLoseStreak", result.MaxLoseStreak },
                { "avgTradeBars", result.AvgTradeBars }
            };
        }

        static Task RunParameterSweep (Dictionary<string, List<Kline>> allData, decimal capital, BacktestOptions options)
        {
            Console.WriteLine ();
            Console.WriteLine ("════════════════════════════════════════════════════════════════");
            Console.WriteLine ("  ПОДБОР ОПТИМАЛЬНЫХ ПОРОГОВ (parameter sweep)");
            Console.WriteLine ("════════════════════════════════════════════════════════════════");
            Console.WriteLine ("  ⚠️ Подбор идёт на тех же данных, на которых оценивается результат:");
            Console.WriteLine ("     это НЕ out-of-sample проверка, «оптимум» легко является переоптимизацией.");
            if (!options.UseValidator || !options.UseAdaptive)
            {
                Console.WriteLine ("  ⚠️ Часть эшелонов выключена флагами ablation — соответствующие пороги sweep не влияют на результат.");
            }
            Console.WriteLine ();

            decimal bestScore = -999999;
            decimal bestVolThresh = 0, bestAtrThresh = 0, bestSlMult = 0, bestPeriodMult = 0;
            int bestRsiLow = 0, bestRsiHigh = 0;
            int totalCombos = 0;

            decimal[] volThresholds = new decimal[] { 6m, 8m, 10m };
            decimal[] atrThresholds = new decimal[] { 0.12m, 0.15m, 0.20m };
            decimal[] slMultipliers = new decimal[] { 0.3m, 0.4m, 0.5m };
            decimal[] periodMultipliers = new decimal[] { 0.2m, 0.3m, 0.4m };
            int[] rsiLowBounds = new int[] { 18, 20 };
            int[] rsiHighBounds = new int[] { 80, 82 };

            foreach (decimal volT in volThresholds)
            {
                foreach (decimal atrT in atrThresholds)
                {
                    foreach (decimal slM in slMultipliers)
                    {
                        foreach (decimal perM in periodMultipliers)
                        {
                            foreach (int rsiL in rsiLowBounds)
                            {
                                foreach (int rsiH in rsiHighBounds)
                                {
                                    totalCombos++;
                                    ValidatorThresholds thresholds = new ValidatorThresholds
                                    {
                                        VolumeRatio = volT,
                                        AtrFraction = atrT,
                                        AdaptiveSlMultiplier = slM,
                                        AdaptivePeriodMultiplier = perM,
                                        RsiLow = rsiL,
                                        RsiHigh = rsiH
                                    };
                                    List<BacktestResult> results = new List<BacktestResult> ();

                                    foreach (KeyValuePair<string, List<Kline>> kvp in allData)
                                    {
                                        BacktestResult r = RunCalibratedBacktest (kvp.Value, capital, options, thresholds);
                                        results.Add (r);
                                    }

                                    decimal avgReturn = results.Average (r => r.TotalReturn);
                                    decimal avgDD = results.Average (r => r.MaxDrawdown);
                                    int totalTrades = results.Sum (r => r.TotalTrades);

                                    decimal score = avgReturn - 0.5m * avgDD;
                                    if (totalTrades >= 30)
                                    {
                                        score += 1m;
                                    }

                                    if (score > bestScore && totalTrades >= 20)
                                    {
                                        bestScore = score;
                                        bestVolThresh = volT;
                                        bestAtrThresh = atrT;
                                        bestSlMult = slM;
                                        bestPeriodMult = perM;
                                        bestRsiLow = rsiL;
                                        bestRsiHigh = rsiH;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            Console.WriteLine ($"  Перебрано комбинаций: {totalCombos}");
            Console.WriteLine ();
            Console.WriteLine ($"  🏆 ОПТИМАЛЬНЫЕ ПОРОГИ:");
            Console.WriteLine ($"    Volume Ratio threshold:   {bestVolThresh}");
            Console.WriteLine ($"    ATR % threshold:          {bestAtrThresh}");
            Console.WriteLine ($"    SL multiplier:            {bestSlMult}");
            Console.WriteLine ($"    Period adaptation:        {bestPeriodMult}");
            Console.WriteLine ($"    RSI bounds:               {bestRsiLow}/{bestRsiHigh}");
            Console.WriteLine ($"    Score:                    {bestScore:F2}");
            Console.WriteLine ();

            Console.WriteLine ("  Результаты с оптимальными порогами:");
            ValidatorThresholds bestThresholds = new ValidatorThresholds
            {
                VolumeRatio = bestVolThresh,
                AtrFraction = bestAtrThresh,
                AdaptiveSlMultiplier = bestSlMult,
                AdaptivePeriodMultiplier = bestPeriodMult,
                RsiLow = bestRsiLow,
                RsiHigh = bestRsiHigh
            };
            List<BacktestResult> optResults = new List<BacktestResult> ();
            foreach (KeyValuePair<string, List<Kline>> kvp in allData)
            {
                BacktestResult r = RunCalibratedBacktest (kvp.Value, capital, options, bestThresholds);
                optResults.Add (r);
                Console.WriteLine ($"    {kvp.Key}: доходность={r.TotalReturn,7:F2}%  winRate={r.WinRate,5:F1}%  сделок={r.TotalTrades,3}  maxDD={r.MaxDrawdown,5:F2}%  PF={r.ProfitFactor,5:F2}  maxWinStreak={r.MaxWinStreak}  maxLoseStreak={r.MaxLoseStreak}  avgBars={r.AvgTradeBars:F1}");
            }
            Console.WriteLine ();
            PrintAggregated ("Оптимальная конфигурация", optResults);
            return Task.CompletedTask;
        }

        // ═══════════════════════════════════════════════════
        //  ЗАГРУЗКА ДАННЫХ С BINANCE (публичное API)
        // ═══════════════════════════════════════════════════

        static async Task<List<Kline>> DownloadKlinesAsync (string symbol, string interval, int limit)
        {
            List<Kline> klines = new List<Kline> ();
            long endTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds ();
            // Одна лишняя свеча: последняя ещё формируется и будет отброшена ниже.
            int fetchLimit = limit + 1;

            while (klines.Count < fetchLimit)
            {
                int batchSize = Math.Min (1000, fetchLimit - klines.Count);
                // Публичные свечи без ключей: data-api.binance.vision — официальный
                // публичный хост Binance, не отдаёт 451 по географии как api.binance.com.
                string url = $"https://data-api.binance.vision/api/v3/klines?symbol={symbol}&interval={interval}&limit={batchSize}&endTime={endTime}";

                try
                {
                    string json = await Http.GetStringAsync (url);
                    List<List<JsonElement>> arr = JsonSerializer.Deserialize<List<List<JsonElement>>> (json)
                        ?? new List<List<JsonElement>> ();
                    if (arr.Count == 0)
                    {
                        break;
                    }

                    List<Kline> batch = new List<Kline> ();
                    foreach (List<JsonElement> candle in arr)
                    {
                        batch.Add (new Kline
                        {
                            OpenTime = DateTimeOffset.FromUnixTimeMilliseconds (candle[0].GetInt64 ()).UtcDateTime,
                            Open = decimal.Parse (candle[1].GetString () ?? "0", CultureInfo.InvariantCulture),
                            High = decimal.Parse (candle[2].GetString () ?? "0", CultureInfo.InvariantCulture),
                            Low = decimal.Parse (candle[3].GetString () ?? "0", CultureInfo.InvariantCulture),
                            Close = decimal.Parse (candle[4].GetString () ?? "0", CultureInfo.InvariantCulture),
                            Volume = decimal.Parse (candle[5].GetString () ?? "0", CultureInfo.InvariantCulture)
                        });
                    }

                    klines.AddRange (batch);
                    // Следующий батч — строго раньше первой свечи этого батча.
                    // Раньше endTime считался от последней свечи, батчи перекрывались,
                    // а Reverse() ломал порядок: данные были с дублями и не по времени.
                    long firstOpenMs = new DateTimeOffset (batch[0].OpenTime, TimeSpan.Zero).ToUnixTimeMilliseconds ();
                    endTime = firstOpenMs - 1;
                    await Task.Delay (200);
                }
                catch (Exception ex)
                {
                    Console.WriteLine ($"\n  ⚠️ Ошибка загрузки: {ex.Message}");
                    break;
                }
            }

            // Сортировка по времени и удаление дублей на границах батчей.
            klines.Sort ((Kline a, Kline b) => a.OpenTime.CompareTo (b.OpenTime));
            List<Kline> deduped = new List<Kline> ();
            foreach (Kline kline in klines)
            {
                if (deduped.Count == 0 || deduped[deduped.Count - 1].OpenTime != kline.OpenTime)
                {
                    deduped.Add (kline);
                }
            }

            // Последняя свеча ещё формируется: сигнал по ней был бы по незакрытой свече.
            TimeSpan duration = IntervalDuration (interval);
            if (duration > TimeSpan.Zero)
            {
                DateTime nowUtc = DateTime.UtcNow;
                deduped.RemoveAll ((Kline k) => k.OpenTime + duration > nowUtc);
            }

            if (deduped.Count > limit)
            {
                deduped.RemoveRange (0, deduped.Count - limit);
            }
            return deduped;
        }

        static TimeSpan IntervalDuration (string interval)
        {
            if (string.IsNullOrEmpty (interval) || interval.Length < 2)
            {
                return TimeSpan.Zero;
            }
            char unit = interval[interval.Length - 1];
            if (!int.TryParse (interval.Substring (0, interval.Length - 1), out int amount) || amount <= 0)
            {
                return TimeSpan.Zero;
            }
            switch (unit)
            {
                case 'm':
                    return TimeSpan.FromMinutes (amount);
                case 'h':
                    return TimeSpan.FromHours (amount);
                case 'd':
                    return TimeSpan.FromDays (amount);
                case 'w':
                    return TimeSpan.FromDays (amount * 7);
                default:
                    return TimeSpan.Zero;
            }
        }

        // Баров в году для годовизации Sharpe: для 1h это 8760 (365*24),
        // а не 252 торговых дня, как было раньше.
        static decimal BarsPerYear (string interval)
        {
            TimeSpan duration = IntervalDuration (interval);
            if (duration <= TimeSpan.Zero)
            {
                return 8760m;
            }
            return 8760m / (decimal)duration.TotalHours;
        }

        // ═══════════════════════════════════════════════════
        //  ВАРИАНТЫ СТРАТЕГИИ (все идут через один честный движок)
        // ═══════════════════════════════════════════════════

        static BacktestResult RunBasicSmaStrategy (List<Kline> klines, decimal capital, BacktestOptions options)
        {
            return RunBacktest (klines, capital, options, SignalVariant.Basic, new ValidatorThresholds ());
        }

        static BacktestResult RunEnhancedStrategy (List<Kline> klines, decimal capital, BacktestOptions options)
        {
            return RunBacktest (klines, capital, options, SignalVariant.Enhanced, new ValidatorThresholds ());
        }

        static BacktestResult RunAllSignalsStrategy (List<Kline> klines, decimal capital, BacktestOptions options)
        {
            return RunBacktest (klines, capital, options, SignalVariant.AllSignals, new ValidatorThresholds ());
        }

        static BacktestResult RunCalibratedBacktest (List<Kline> klines, decimal capital, BacktestOptions options, ValidatorThresholds thresholds)
        {
            return RunBacktest (klines, capital, options, SignalVariant.Calibrated, thresholds);
        }

        enum SignalVariant
        {
            Basic,
            Enhanced,
            AllSignals,
            Calibrated
        }

        class BacktestOptions
        {
            public decimal CommissionRate { get; set; } = SpotTakerCommissionRate;
            public decimal SlippageRate { get; set; } = DefaultSlippageRate;
            public decimal RiskFraction { get; set; } = DefaultRiskFraction;
            public decimal MaxNotionalFraction { get; set; } = DefaultMaxNotionalFraction;
            public decimal MinNotional { get; set; } = DefaultMinNotional;
            public int FastSmaPeriod { get; set; } = DefaultFastSmaPeriod;
            public int SlowSmaPeriod { get; set; } = DefaultSlowSmaPeriod;
            public decimal StopLossFraction { get; set; } = DefaultStopLossFraction;
            public decimal TakeProfitFraction { get; set; } = DefaultTakeProfitFraction;
            // Ablation эшелонов. NewsRequested ни на что не влияет: NewsSentinel
            // в бэктесте не эмулируется (нет исторических новостей).
            public bool UseAdaptive { get; set; } = true;
            public bool UseValidator { get; set; } = true;
            public bool UseLsma { get; set; } = true;
            public bool NewsRequested { get; set; } = true;
            public decimal BarsPerYear { get; set; } = 8760m;
        }

        // Пороги по умолчанию = TradingSettings: ValidatorVolumeThreshold=8,
        // ValidatorAtrThreshold=0.15, ValidatorRsiLow/High=20/80,
        // AdaptiveSlMultiplier=0.4, AdaptivePeriodMultiplier=0.3.
        class ValidatorThresholds
        {
            public decimal VolumeRatio { get; set; } = 8m;
            public decimal AtrFraction { get; set; } = 0.15m;
            public int RsiLow { get; set; } = 20;
            public int RsiHigh { get; set; } = 80;
            public decimal AdaptiveSlMultiplier { get; set; } = 0.4m;
            public decimal AdaptivePeriodMultiplier { get; set; } = 0.3m;
        }

        class SignalSet
        {
            public bool[] Buy { get; set; } = new bool[0];
            public bool[] Sell { get; set; } = new bool[0];
            // SL/TP долей цены входа, зафиксированные на сигнальной свече
            // (для Adaptive зависят от волатильности в момент сигнала).
            public decimal[] StopLossFraction { get; set; } = new decimal[0];
            public decimal[] TakeProfitFraction { get; set; } = new decimal[0];
        }

        // Учёт одной открытой позиции и статистики сделок в деньгах.
        class TradeLedger
        {
            private readonly decimal commissionRate;
            private readonly decimal slippageRate;

            public TradeLedger (decimal capital, decimal commissionRate, decimal slippageRate)
            {
                Cash = capital;
                this.commissionRate = commissionRate;
                this.slippageRate = slippageRate;
            }

            public decimal Cash { get; private set; }
            public decimal Quantity { get; private set; }
            public decimal EntryPrice { get; private set; }
            public decimal StopPrice { get; private set; }
            public decimal TakePrice { get; private set; }
            public int EntryIndex { get; private set; }
            public int Winning { get; private set; }
            public int Losing { get; private set; }
            public int TotalTradeBars { get; private set; }
            public int MaxWinStreak { get; private set; }
            public int MaxLoseStreak { get; private set; }
            public decimal GrossProfit { get; private set; }
            public decimal GrossLoss { get; private set; }
            public decimal TotalFees { get; private set; }
            public int SkippedMinNotional { get; private set; }
            private decimal entryCostTotal;
            private int currentWinStreak;
            private int currentLoseStreak;

            public bool IsOpen
            {
                get { return Quantity > 0m; }
            }

            // Вход по open свечи исполнения с проскальзыванием вверх.
            // Сайзинг: нотионал = (баланс * риск%) / дистанция стопа,
            // кап нотионала долей баланса; ниже MIN_NOTIONAL — пропуск.
            public void TryOpen (decimal openPrice, decimal stopLossFraction, decimal takeProfitFraction, int candleIndex, BacktestOptions options)
            {
                if (IsOpen || openPrice <= 0m || stopLossFraction <= 0m || Cash <= 0m)
                {
                    return;
                }
                decimal entryExecPrice = openPrice * (1m + slippageRate);
                decimal riskBudget = Cash * options.RiskFraction;
                decimal notional = riskBudget / stopLossFraction;
                decimal notionalCap = Cash * options.MaxNotionalFraction;
                if (notional > notionalCap)
                {
                    notional = notionalCap;
                }
                // Нотионал плюс комиссия входа не должны превышать наличные.
                decimal affordableNotional = Cash / (1m + commissionRate);
                if (notional > affordableNotional)
                {
                    notional = affordableNotional;
                }
                if (notional < options.MinNotional)
                {
                    SkippedMinNotional++;
                    return;
                }
                decimal fee = notional * commissionRate;
                Cash -= notional + fee;
                TotalFees += fee;
                Quantity = notional / entryExecPrice;
                EntryPrice = entryExecPrice;
                entryCostTotal = notional + fee;
                StopPrice = entryExecPrice * (1m - stopLossFraction);
                TakePrice = entryExecPrice * (1m + takeProfitFraction);
                EntryIndex = candleIndex;
            }

            // Выход по базовой цене (open при сигнале/гэпе, цена стопа/тейка
            // внутри свечи, close в конце данных) с проскальзыванием вниз
            // и комиссией. PnL считается в деньгах с учётом обеих комиссий.
            public void CloseAt (decimal basePrice, int candleIndex)
            {
                if (!IsOpen)
                {
                    return;
                }
                decimal exitExecPrice = basePrice * (1m - slippageRate);
                decimal proceeds = Quantity * exitExecPrice;
                decimal fee = proceeds * commissionRate;
                Cash += proceeds - fee;
                TotalFees += fee;
                decimal pnl = (proceeds - fee) - entryCostTotal;
                TotalTradeBars += candleIndex - EntryIndex;
                if (pnl > 0m)
                {
                    Winning++;
                    GrossProfit += pnl;
                    currentWinStreak++;
                    currentLoseStreak = 0;
                    if (currentWinStreak > MaxWinStreak)
                    {
                        MaxWinStreak = currentWinStreak;
                    }
                }
                else
                {
                    Losing++;
                    GrossLoss += -pnl;
                    currentLoseStreak++;
                    currentWinStreak = 0;
                    if (currentLoseStreak > MaxLoseStreak)
                    {
                        MaxLoseStreak = currentLoseStreak;
                    }
                }
                Quantity = 0m;
                EntryPrice = 0m;
                entryCostTotal = 0m;
            }
        }

        // ═══════════════════════════════════════════════════
        //  ГЕНЕРАЦИЯ СИГНАЛОВ (только по закрытым свечам)
        // ═══════════════════════════════════════════════════

        static List<decimal> GetCachedSma (Dictionary<int, List<decimal>> cache, List<decimal> closes, int period)
        {
            if (!cache.TryGetValue (period, out List<decimal> sma))
            {
                sma = CalcSMA (closes, period);
                cache[period] = sma;
            }
            return sma;
        }

        static SignalSet GenerateSignals (List<Kline> klines, BacktestOptions options, SignalVariant variant, ValidatorThresholds thresholds)
        {
            int count = klines.Count;
            List<decimal> closes = klines.Select (k => k.Close).ToList ();
            List<decimal> highs = klines.Select (k => k.High).ToList ();
            List<decimal> lows = klines.Select (k => k.Low).ToList ();
            List<decimal> volumes = klines.Select (k => k.Volume).ToList ();

            bool useAdaptive = (variant == SignalVariant.Enhanced || variant == SignalVariant.Calibrated) && options.UseAdaptive;
            bool useValidator = (variant == SignalVariant.Enhanced || variant == SignalVariant.Calibrated) && options.UseValidator;
            bool useLsma = variant != SignalVariant.Basic && options.UseLsma;

            List<decimal> rsi = CalcRSI (closes, 14);
            List<decimal> atrList = CalcATR (highs, lows, closes, 14);
            (List<decimal> upper, List<decimal> lower) bb = CalcBollingerBands (closes, 20);
            List<decimal> macd = CalcMACD (closes);
            List<decimal> lsma = useLsma ? CalcLSMA (closes, 20) : new List<decimal> ();

            // Значения SMA на каждой свече; Adaptive меняет эффективные периоды
            // от волатильности. Раньше адаптивный SMA пересчитывался целиком на
            // каждой свече и мутировал общий массив — теперь кэш по периоду.
            Dictionary<int, List<decimal>> smaCache = new Dictionary<int, List<decimal>> ();
            List<decimal> fastValue = GetCachedSma (smaCache, closes, options.FastSmaPeriod);
            List<decimal> slowValue = GetCachedSma (smaCache, closes, options.SlowSmaPeriod);
            decimal[] fastAt = fastValue.ToArray ();
            decimal[] slowAt = slowValue.ToArray ();

            SignalSet signals = new SignalSet
            {
                Buy = new bool[count],
                Sell = new bool[count],
                StopLossFraction = Enumerable.Repeat (options.StopLossFraction, count).ToArray (),
                TakeProfitFraction = Enumerable.Repeat (options.TakeProfitFraction, count).ToArray ()
            };

            if (useAdaptive)
            {
                for (int i = 100; i < count; i++)
                {
                    List<decimal> recentAtr = atrList.Skip (Math.Max (0, i - 100)).Take (100).Where (v => v > 0).ToList ();
                    List<decimal> olderAtr = atrList.Skip (Math.Max (0, i - 200)).Take (Math.Max (0, Math.Min (100, i - 100))).Where (v => v > 0).ToList ();
                    if (recentAtr.Count <= 10 || olderAtr.Count <= 10)
                    {
                        continue;
                    }
                    decimal atrRatio = olderAtr.Average () > 0 ? recentAtr.Last () / olderAtr.Average () : 1m;
                    decimal adaptiveFactor = Math.Clamp (MapRange (atrRatio, 0.5m, 2.0m, 0.7m, 1.5m), 0.5m, 1.5m);
                    int effectiveFast = Math.Max (3, (int)Math.Round (options.FastSmaPeriod * (1m + (adaptiveFactor - 1m) * thresholds.AdaptivePeriodMultiplier)));
                    int effectiveSlow = Math.Max (effectiveFast + 3, (int)Math.Round (options.SlowSmaPeriod * (1m + (adaptiveFactor - 1m) * thresholds.AdaptivePeriodMultiplier)));
                    fastAt[i] = GetCachedSma (smaCache, closes, effectiveFast)[i];
                    slowAt[i] = GetCachedSma (smaCache, closes, effectiveSlow)[i];
                    // SL и TP масштабируются одним множителем, как в живой логике;
                    // значения фиксируются на сигнальной свече и не «плавают» в позиции.
                    signals.StopLossFraction[i] = options.StopLossFraction * (1m + (adaptiveFactor - 1m) * thresholds.AdaptiveSlMultiplier);
                    signals.TakeProfitFraction[i] = options.TakeProfitFraction * (1m + (adaptiveFactor - 1m) * thresholds.AdaptiveSlMultiplier);
                }
            }

            int startIdx = options.SlowSmaPeriod + 10;
            for (int i = startIdx; i < count; i++)
            {
                decimal price = closes[i];
                bool buySignal = false;
                bool sellSignal = false;

                // 1. SMA crossover с подтверждением (как раньше).
                if (i > 0 && fastAt[i] > 0 && slowAt[i] > 0 && fastAt[i - 1] > 0 && slowAt[i - 1] > 0)
                {
                    bool crossUp = fastAt[i - 1] <= slowAt[i - 1] && fastAt[i] > slowAt[i];
                    bool crossDown = fastAt[i - 1] >= slowAt[i - 1] && fastAt[i] < slowAt[i];
                    if (crossUp)
                    {
                        bool confirmation = rsi[i] < 40 || price <= bb.lower[i] || (macd[i] > 0 && macd[i] > macd[Math.Max (0, i - 1)]);
                        if (confirmation)
                        {
                            buySignal = true;
                        }
                    }
                    if (crossDown)
                    {
                        bool confirmation = rsi[i] > 60 || price >= bb.upper[i] || (macd[i] < 0 && macd[i] < macd[Math.Max (0, i - 1)]);
                        if (confirmation)
                        {
                            sellSignal = true;
                        }
                    }
                }

                if (variant == SignalVariant.AllSignals)
                {
                    // 2. RSI extreme + LSMA trend
                    if (!buySignal && !sellSignal && lsma.Count > 0 && lsma[i] > 0 && i > 1)
                    {
                        if (rsi[i] < 30 && price > lsma[i])
                        {
                            buySignal = true;
                        }
                        else if (rsi[i] > 70 && price < lsma[i])
                        {
                            sellSignal = true;
                        }
                    }

                    // 3. MACD histogram reversal
                    if (!buySignal && !sellSignal && i > 0)
                    {
                        decimal prevMacd = macd[Math.Max (0, i - 1)];
                        if (macd[i] > 0 && prevMacd <= 0 && rsi[i] < 45)
                        {
                            buySignal = true;
                        }
                        else if (macd[i] < 0 && prevMacd >= 0 && rsi[i] > 55)
                        {
                            sellSignal = true;
                        }
                    }

                    // 4. BB bounce
                    if (!buySignal && !sellSignal && bb.lower[i] > 0 && bb.upper[i] > 0)
                    {
                        if (price <= bb.lower[i] * 1.002m && rsi[i] < 35)
                        {
                            buySignal = true;
                        }
                        else if (price >= bb.upper[i] * 0.998m && rsi[i] > 65)
                        {
                            sellSignal = true;
                        }
                    }
                }

                // LSMA-фильтр против тренда.
                if (useLsma && lsma.Count > 0 && lsma[i] > 0 && i > 1)
                {
                    bool lsmaUptrend = closes[i] > lsma[i] && lsma[i] > lsma[i - 1];
                    bool lsmaDowntrend = closes[i] < lsma[i] && lsma[i] < lsma[i - 1];
                    if (buySignal && lsmaDowntrend)
                    {
                        buySignal = false;
                    }
                    if (sellSignal && lsmaUptrend)
                    {
                        sellSignal = false;
                    }
                }

                // Validator (упрощённая эмуляция): risk-flag режет оба сигнала.
                if (useValidator)
                {
                    decimal avgVol20 = volumes.Skip (Math.Max (0, i - 20)).Take (20).Average ();
                    decimal volRatio = avgVol20 > 0 ? volumes[i] / avgVol20 : 1m;
                    decimal atrPercent = closes[i] > 0 && atrList[i] > 0 ? atrList[i] / closes[i] : 0;
                    bool riskFlag = volRatio > thresholds.VolumeRatio
                        || atrPercent > thresholds.AtrFraction
                        || rsi[i] > thresholds.RsiHigh
                        || rsi[i] < thresholds.RsiLow;
                    if (riskFlag)
                    {
                        buySignal = false;
                        sellSignal = false;
                    }
                }

                signals.Buy[i] = buySignal;
                signals.Sell[i] = sellSignal;
            }

            return signals;
        }

        // ═══════════════════════════════════════════════════
        //  ЧЕСТНЫЙ ДВИЖОК: сигнал по закрытой свече i,
        //  исполнение по open свечи i+1, SL/TP внутри свечи
        // ═══════════════════════════════════════════════════

        static BacktestResult RunBacktest (List<Kline> klines, decimal capital, BacktestOptions options, SignalVariant variant, ValidatorThresholds thresholds)
        {
            int count = klines.Count;
            int firstExecutionIndex = options.SlowSmaPeriod + 11;
            List<decimal> equityCurve = new List<decimal> { capital };
            TradeLedger ledger = new TradeLedger (capital, options.CommissionRate, options.SlippageRate);

            if (count <= firstExecutionIndex)
            {
                return BuildResult (ledger, capital, equityCurve, 0m, options);
            }

            SignalSet signals = GenerateSignals (klines, options, variant, thresholds);
            decimal buyAndHoldReturn = ComputeBuyAndHoldReturn (klines, capital, options, firstExecutionIndex);

            for (int j = firstExecutionIndex; j < count; j++)
            {
                Kline candle = klines[j];
                int signalIndex = j - 1;

                // Исполнение по open: вход, если были вне позиции, либо выход
                // по sell-сигналу. Переворота в той же свече нет.
                if (!ledger.IsOpen && signals.Buy[signalIndex])
                {
                    ledger.TryOpen (candle.Open, signals.StopLossFraction[signalIndex], signals.TakeProfitFraction[signalIndex], j, options);
                }
                else if (ledger.IsOpen && signals.Sell[signalIndex])
                {
                    ledger.CloseAt (candle.Open, j);
                }

                // SL/TP внутри свечи по high/low, включая свечу входа.
                // При достижении обоих уровней в одной свече приоритет у стопа:
                // порядок движения внутри свечи неизвестен, берём худший исход.
                // При гэпе через уровень выход по open, а не по цене уровня.
                if (ledger.IsOpen)
                {
                    bool stopHit = candle.Low <= ledger.StopPrice;
                    bool takeHit = candle.High >= ledger.TakePrice;
                    if (stopHit)
                    {
                        decimal basePrice = candle.Open < ledger.StopPrice ? candle.Open : ledger.StopPrice;
                        ledger.CloseAt (basePrice, j);
                    }
                    else if (takeHit)
                    {
                        decimal basePrice = candle.Open > ledger.TakePrice ? candle.Open : ledger.TakePrice;
                        ledger.CloseAt (basePrice, j);
                    }
                }

                // Mark-to-market по close свечи.
                equityCurve.Add (ledger.Cash + ledger.Quantity * candle.Close);
            }

            // Финальная открытая позиция закрывается с проскальзыванием и комиссией.
            if (ledger.IsOpen)
            {
                ledger.CloseAt (klines[count - 1].Close, count - 1);
                equityCurve.Add (ledger.Cash);
            }

            return BuildResult (ledger, capital, equityCurve, buyAndHoldReturn, options);
        }

        // Бенчмарк: вся сумма в активе с первой свечи исполнения до конца,
        // с теми же комиссией и проскальзыванием, без сайзинга и MIN_NOTIONAL.
        static decimal ComputeBuyAndHoldReturn (List<Kline> klines, decimal capital, BacktestOptions options, int firstExecutionIndex)
        {
            if (capital <= 0m || firstExecutionIndex >= klines.Count)
            {
                return 0m;
            }
            decimal entryExecPrice = klines[firstExecutionIndex].Open * (1m + options.SlippageRate);
            if (entryExecPrice <= 0m)
            {
                return 0m;
            }
            decimal notional = capital / (1m + options.CommissionRate);
            decimal quantity = notional / entryExecPrice;
            decimal exitExecPrice = klines[klines.Count - 1].Close * (1m - options.SlippageRate);
            decimal proceeds = quantity * exitExecPrice;
            decimal finalCash = proceeds * (1m - options.CommissionRate);
            return (finalCash - capital) / capital * 100m;
        }

        static BacktestResult BuildResult (TradeLedger ledger, decimal capitalStart, List<decimal> equityCurve, decimal buyAndHoldReturn, BacktestOptions options)
        {
            decimal finalEquity = ledger.Cash;
            decimal totalReturn = capitalStart > 0m ? (finalEquity - capitalStart) / capitalStart * 100m : 0m;
            int totalTrades = ledger.Winning + ledger.Losing;
            decimal winRate = totalTrades > 0 ? (decimal)ledger.Winning / totalTrades * 100m : 0m;

            // Profit factor по деньгам, а не по количеству сделок.
            decimal profitFactor = 0m;
            if (ledger.GrossLoss > 0m)
            {
                profitFactor = ledger.GrossProfit / ledger.GrossLoss;
            }
            else if (ledger.GrossProfit > 0m)
            {
                profitFactor = ProfitFactorCapWhenNoLosses;
            }

            // Max drawdown по всей equity curve (mark-to-market),
            // а не только в моменты закрытия сделок.
            decimal peak = equityCurve.Count > 0 ? equityCurve[0] : capitalStart;
            decimal maxDrawdown = 0m;
            foreach (decimal equity in equityCurve)
            {
                if (equity > peak)
                {
                    peak = equity;
                }
                if (peak > 0m)
                {
                    decimal drawdown = (peak - equity) / peak * 100m;
                    if (drawdown > maxDrawdown)
                    {
                        maxDrawdown = drawdown;
                    }
                }
            }

            // Sharpe по доходностям между свечами equity curve,
            // годовизация sqrt(баров в году): для 1h sqrt(8760).
            decimal sharpe = 0m;
            if (equityCurve.Count > 2)
            {
                List<decimal> returns = new List<decimal> ();
                for (int j = 1; j < equityCurve.Count; j++)
                {
                    if (equityCurve[j - 1] > 0m)
                    {
                        returns.Add ((equityCurve[j] - equityCurve[j - 1]) / equityCurve[j - 1]);
                    }
                }
                if (returns.Count > 1)
                {
                    decimal avg = returns.Average ();
                    decimal std = StdDev (returns);
                    sharpe = std > 0m ? avg / std * (decimal)Math.Sqrt ((double)options.BarsPerYear) : 0m;
                }
            }

            return new BacktestResult
            {
                TotalReturn = totalReturn,
                BuyAndHoldReturn = buyAndHoldReturn,
                FinalEquity = finalEquity,
                WinRate = winRate,
                TotalTrades = totalTrades,
                WinningTrades = ledger.Winning,
                LosingTrades = ledger.Losing,
                MaxDrawdown = maxDrawdown,
                SharpeRatio = sharpe,
                ProfitFactor = profitFactor,
                GrossProfit = ledger.GrossProfit,
                GrossLoss = ledger.GrossLoss,
                TotalFees = ledger.TotalFees,
                SkippedMinNotional = ledger.SkippedMinNotional,
                EquityCurve = equityCurve,
                MaxWinStreak = ledger.MaxWinStreak,
                MaxLoseStreak = ledger.MaxLoseStreak,
                AvgTradeBars = totalTrades > 0 ? (decimal)ledger.TotalTradeBars / totalTrades : 0m
            };
        }

        // ═══════════════════════════════════════════════════
        //  ИНДИКАТОРЫ
        // ═══════════════════════════════════════════════════

        static List<decimal> CalcSMA (List<decimal> data, int period)
        {
            List<decimal> result = new List<decimal> (data.Count);
            decimal sum = 0;
            for (int i = 0; i < data.Count; i++)
            {
                sum += data[i];
                if (i >= period)
                {
                    sum -= data[i - period];
                }
                result.Add (i >= period - 1 ? sum / period : 0);
            }
            return result;
        }

        static List<decimal> CalcRSI (List<decimal> data, int period)
        {
            List<decimal> result = Enumerable.Repeat (50m, data.Count).ToList ();
            if (data.Count <= period)
            {
                return result;
            }

            decimal avgGain = 0, avgLoss = 0;
            for (int i = 1; i <= period; i++)
            {
                decimal diff = data[i] - data[i - 1];
                if (diff > 0)
                {
                    avgGain += diff;
                }
                else
                {
                    avgLoss += Math.Abs (diff);
                }
            }
            avgGain /= period;
            avgLoss /= period;
            result[period] = avgLoss == 0 ? 100 : 100 - 100 / (1 + avgGain / avgLoss);

            for (int i = period + 1; i < data.Count; i++)
            {
                decimal diff = data[i] - data[i - 1];
                decimal gain = diff > 0 ? diff : 0;
                decimal loss = diff < 0 ? Math.Abs (diff) : 0;
                avgGain = (avgGain * (period - 1) + gain) / period;
                avgLoss = (avgLoss * (period - 1) + loss) / period;
                result[i] = avgLoss == 0 ? 100 : 100 - 100 / (1 + avgGain / avgLoss);
            }
            return result;
        }

        static List<decimal> CalcATR (List<decimal> highs, List<decimal> lows, List<decimal> closes, int period)
        {
            List<decimal> result = Enumerable.Repeat (0m, closes.Count).ToList ();
            if (closes.Count <= 1)
            {
                return result;
            }

            List<decimal> tr = new List<decimal> { highs[0] - lows[0] };
            for (int i = 1; i < closes.Count; i++)
            {
                decimal tr1 = highs[i] - lows[i];
                decimal tr2 = Math.Abs (highs[i] - closes[i - 1]);
                decimal tr3 = Math.Abs (lows[i] - closes[i - 1]);
                tr.Add (Math.Max (tr1, Math.Max (tr2, tr3)));
            }

            decimal currentAtr = tr.Take (period).Average ();
            if (period - 1 < result.Count)
            {
                result[period - 1] = currentAtr;
            }
            for (int i = period; i < tr.Count; i++)
            {
                currentAtr = (currentAtr * (period - 1) + tr[i]) / period;
                result[i] = currentAtr;
            }
            return result;
        }

        static (List<decimal> upper, List<decimal> lower) CalcBollingerBands (List<decimal> data, int period)
        {
            List<decimal> upper = Enumerable.Repeat (0m, data.Count).ToList ();
            List<decimal> lower = Enumerable.Repeat (0m, data.Count).ToList ();
            List<decimal> sma = CalcSMA (data, period);

            for (int i = period - 1; i < data.Count; i++)
            {
                decimal sumSq = 0;
                for (int j = 0; j < period; j++)
                {
                    sumSq += (data[i - j] - sma[i]) * (data[i - j] - sma[i]);
                }
                decimal stdDev = (decimal)Math.Sqrt ((double)(sumSq / period));
                upper[i] = sma[i] + 2 * stdDev;
                lower[i] = sma[i] - 2 * stdDev;
            }
            return (upper, lower);
        }

        static List<decimal> CalcMACD (List<decimal> data)
        {
            List<decimal> fast = CalcEMA (data, 12);
            List<decimal> slow = CalcEMA (data, 26);
            List<decimal> macdLine = new List<decimal> ();
            for (int i = 0; i < data.Count; i++)
            {
                macdLine.Add (fast[i] > 0 && slow[i] > 0 ? fast[i] - slow[i] : 0);
            }
            return macdLine;
        }

        static List<decimal> CalcEMA (List<decimal> data, int period)
        {
            List<decimal> result = Enumerable.Repeat (0m, data.Count).ToList ();
            if (data.Count == 0)
            {
                return result;
            }
            decimal mult = 2.0m / (period + 1);
            result[0] = data[0];
            for (int i = 1; i < data.Count; i++)
            {
                result[i] = (data[i] - result[i - 1]) * mult + result[i - 1];
            }
            return result;
        }

        static List<decimal> CalcLSMA (List<decimal> data, int period)
        {
            List<decimal> result = Enumerable.Repeat (0m, data.Count).ToList ();
            if (data.Count < period)
            {
                return result;
            }

            for (int i = period - 1; i < data.Count; i++)
            {
                decimal sumX = 0, sumY = 0, sumXY = 0, sumX2 = 0;
                for (int j = 0; j < period; j++)
                {
                    decimal x = j;
                    decimal y = data[i - period + 1 + j];
                    sumX += x;
                    sumY += y;
                    sumXY += x * y;
                    sumX2 += x * x;
                }
                decimal denom = period * sumX2 - sumX * sumX;
                if (denom == 0)
                {
                    result[i] = sumY / period;
                    continue;
                }
                decimal slope = (period * sumXY - sumX * sumY) / denom;
                decimal intercept = (sumY - slope * sumX) / period;
                result[i] = intercept + slope * (period - 1);
            }
            return result;
        }

        static decimal MapRange (decimal value, decimal fromLow, decimal fromHigh, decimal toLow, decimal toHigh)
        {
            value = Math.Clamp (value, fromLow, fromHigh);
            decimal t = (value - fromLow) / (fromHigh - fromLow);
            return toLow + t * (toHigh - toLow);
        }

        static decimal StdDev (List<decimal> values)
        {
            if (values.Count == 0)
            {
                return 0;
            }
            decimal avg = values.Average ();
            decimal sumSq = values.Select (v => (v - avg) * (v - avg)).Sum ();
            return (decimal)Math.Sqrt ((double)(sumSq / values.Count));
        }

        // ═══════════════════════════════════════════════════
        //  МОДЕЛИ ДАННЫХ
        // ═══════════════════════════════════════════════════

        class Kline
        {
            public DateTime OpenTime { get; set; }
            public decimal Open { get; set; }
            public decimal High { get; set; }
            public decimal Low { get; set; }
            public decimal Close { get; set; }
            public decimal Volume { get; set; }
        }

        class BacktestResult
        {
            public decimal TotalReturn { get; set; }
            public decimal BuyAndHoldReturn { get; set; }
            public decimal FinalEquity { get; set; }
            public decimal WinRate { get; set; }
            public int TotalTrades { get; set; }
            public int WinningTrades { get; set; }
            public int LosingTrades { get; set; }
            public decimal MaxDrawdown { get; set; }
            public decimal SharpeRatio { get; set; }
            public decimal ProfitFactor { get; set; }
            public decimal GrossProfit { get; set; }
            public decimal GrossLoss { get; set; }
            public decimal TotalFees { get; set; }
            public int SkippedMinNotional { get; set; }
            public List<decimal> EquityCurve { get; set; } = new List<decimal> ();
            public int MaxWinStreak { get; set; }
            public int MaxLoseStreak { get; set; }
            public decimal AvgTradeBars { get; set; }
        }
    }
}