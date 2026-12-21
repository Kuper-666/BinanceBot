using Microsoft.ML;
using Microsoft.ML.Data;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace BinanceBotWpf.Services.Strategies
{
    public class SignalValidator
    {
        private readonly Action<string> _logger;
        private readonly decimal _volumeThreshold;
        private readonly decimal _atrThreshold;
        private readonly int _rsiLow;
        private readonly int _rsiHigh;
        private MLContext _mlContext;
        private ITransformer _onnxModel;
        private bool _modelLoaded;
        private PredictionEngine<SignalValidationInput, OnnxSignalOutput> _predEngine;

        private static readonly string[] _onnxCandidatePaths = new[]
        {
            "ML/signal_validator.onnx",
            "signal_validator.onnx",
            "Models/signal_validator.onnx",
        };

        public bool IsModelLoaded => _modelLoaded;

        private readonly decimal _minConfidence;

        public SignalValidator(Action<string> logger, decimal volumeThreshold = 8.0m, decimal atrThreshold = 0.15m, int rsiLow = 20, int rsiHigh = 80, decimal minConfidence = 0.55m)
        {
            _logger = logger;
            _volumeThreshold = volumeThreshold;
            _atrThreshold = atrThreshold;
            _rsiLow = rsiLow;
            _rsiHigh = rsiHigh;
            _minConfidence = minConfidence;
            LoadOnnxModel ();
        }

        private void LoadOnnxModel()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string foundPath = null;

            foreach (var candidate in _onnxCandidatePaths)
            {
                string full = Path.Combine (baseDir, candidate);
                if (File.Exists (full)) { foundPath = full; break; }
            }

            if (foundPath == null)
            {
                _logger?.Invoke ("ℹ️ ONNX модель не найдена — используется эврическая валидация.");
                return;
            }

            try
            {
                _mlContext = new MLContext ();
                _onnxModel = _mlContext.Model.Load (foundPath, out _);
                _predEngine = _mlContext.Model.CreatePredictionEngine<SignalValidationInput, OnnxSignalOutput> (_onnxModel);
                _modelLoaded = true;
                _logger?.Invoke ($"✅ ONNX валидатор загружен: {foundPath}");
            }
            catch (Exception ex)
            {
                _logger?.Invoke ($"⚠️ Ошибка загрузки ONNX: {ex.Message}. Используется эврическая валидация.");
            }
        }

        public ValidationResult Validate(SignalValidationInput input)
        {
            // ONNX-путь получает вход как есть: нормировка MACD на цену сделана только
            // в эвристике, менять распределение фич обученной модели здесь нельзя.
            if (_modelLoaded && _onnxModel != null)
            {
                return ValidateWithOnnx (input);
            }
            return ValidateHeuristic (input);
        }

        private ValidationResult ValidateWithOnnx(SignalValidationInput input)
        {
            try
            {
                var prediction = _predEngine.Predict (input);

                return new ValidationResult
                {
                    IsValid = prediction.IsValid,
                    Confidence = prediction.Confidence,
                    RiskFlag = prediction.RiskFlag,
                    Method = "ONNX"
                };
            }
            catch (Exception ex)
            {
                _logger?.Invoke ($"⚠️ ONNX ошибка: {ex.Message}. Fallback на эвристику.");
                return ValidateHeuristic (input);
            }
        }

        private ValidationResult ValidateHeuristic(SignalValidationInput input)
        {
            // Все пороги здесь относительные (доли цены / отношения), а не абсолютные:
            // абсолютный порог MACD |hist| > 0.001 для BTC срабатывал всегда, а для
            // дешёвых монет (ADA ~0.1) — почти никогда. RSI/VolumeRatio/AtrPercent/
            // BbWidth безразмерны по построению (BbWidth в стратегии считается как
            // (upper-lower)/price, AtrPercent — как atr/price).
            float confidence = 0.5f;
            bool riskFlag = false;
            int positiveFactors = 0;
            int totalFactors = 0;

            // RSI оцениваем направленно, в согласии со стратегией: она специально
            // генерирует покупки при RSI<30 и продажи при RSI>70, поэтому штрафовать
            // покупку за RSI<_rsiLow (как раньше) — значит вето на собственный сигнал.
            // Штрафуется только вход против экстрима: покупка в перекупленности и
            // продажа в перепроданности («погоня за ценой»).
            totalFactors++;
            bool rsiExtremeAligned = ( input.SignalDirection == 1 && input.Rsi <= _rsiLow )
                || ( input.SignalDirection == -1 && input.Rsi >= _rsiHigh );
            bool rsiExtremeAgainst = ( input.SignalDirection == 1 && input.Rsi >= _rsiHigh )
                || ( input.SignalDirection == -1 && input.Rsi <= _rsiLow );
            if (rsiExtremeAligned)
            {
                positiveFactors++;
                confidence += 0.1f;
            }
            else if (rsiExtremeAgainst)
            {
                confidence -= 0.1f;
            }
            else
            {
                // Нейтральная зона: сигнал стратегии не противоречит, но и не усилен.
                positiveFactors++;
                confidence += 0.05f;
            }

            totalFactors++;
            if (input.VolumeRatio > 0.8f && input.VolumeRatio < 3.0f)
            {
                positiveFactors++;
                confidence += 0.1f;
            }
            else if (input.VolumeRatio > (float)_volumeThreshold)
            {
                riskFlag = true;
                confidence -= 0.15f;
            }

            totalFactors++;
            if (input.AtrPercent > 0.005f && input.AtrPercent < 0.08f)
            {
                positiveFactors++;
                confidence += 0.05f;
            }
            else if (input.AtrPercent > (float)_atrThreshold)
            {
                riskFlag = true;
                confidence -= 0.2f;
            }

            // MACD нормируем на цену: hist/price — безразмерная доля, одинаковая
            // шкала для BTC и для ADA. Полный вес фактора при |hist| >= 0.01% цены
            // (тот же относительный порог, что в TradingStrategy), дальше вес
            // убывает пропорционально, а не обрывается ступенькой: знак гистограммы
            // учитывается всегда, величина — по силе импульса.
            totalFactors++;
            float macdRelative = input.Price > 0 ? input.MacdHistogram / input.Price : 0f;
            float macdStrength = Math.Clamp (Math.Abs (macdRelative) / 0.0001f, 0f, 1f);
            if (macdStrength > 0f)
            {
                bool macdAligns = ( input.SignalDirection == 1 && input.MacdHistogram > 0 ) ||
                                  ( input.SignalDirection == -1 && input.MacdHistogram < 0 );
                if (macdAligns)
                {
                    if (macdStrength >= 0.5f)
                    {
                        positiveFactors++;
                    }
                    confidence += 0.1f * macdStrength;
                }
                else
                {
                    confidence -= 0.1f * macdStrength;
                }
            }

            totalFactors++;
            if (input.BbWidth > 0.01f && input.BbWidth < 0.15f)
            {
                positiveFactors++;
                confidence += 0.05f;
            }

            totalFactors++;
            if (input.Price > 0 && input.SmaFast > 0 && input.SmaSlow > 0)
            {
                bool trendAligns = ( input.SignalDirection == 1 && input.Price > input.SmaFast && input.SmaFast > input.SmaSlow ) ||
                                   ( input.SignalDirection == -1 && input.Price < input.SmaFast && input.SmaFast < input.SmaSlow );
                if (trendAligns)
                {
                    positiveFactors++;
                    confidence += 0.1f;
                }
            }

            confidence = Math.Clamp (confidence, 0f, 1f);

            if (totalFactors > 0 && positiveFactors < totalFactors * 0.4)
            {
                riskFlag = true;
            }

            bool isValid = confidence > (float)_minConfidence && !riskFlag;

            _logger?.Invoke ($"🔍 Эврическая валидация: valid={isValid}, conf={confidence:P0}, risk={riskFlag} ({positiveFactors}/{totalFactors} factors)");

            return new ValidationResult
            {
                IsValid = isValid,
                Confidence = confidence,
                RiskFlag = riskFlag,
                Method = "Heuristic"
            };
        }
    }

    public class SignalValidationInput
    {
        [LoadColumn (0)] public float Price { get; set; }
        [LoadColumn (1)] public float Rsi { get; set; }
        [LoadColumn (2)] public float MacdHistogram { get; set; }
        [LoadColumn (3)] public float BbWidth { get; set; }
        [LoadColumn (4)] public float AtrPercent { get; set; }
        [LoadColumn (5)] public float VolumeRatio { get; set; }
        [LoadColumn (6)] public float SmaFast { get; set; }
        [LoadColumn (7)] public float SmaSlow { get; set; }
        [LoadColumn (8)] public float SignalDirection { get; set; }
    }

    public class OnnxSignalOutput
    {
        [ColumnName ("IsValid")] public bool IsValid { get; set; }
        [ColumnName ("Confidence")] public float Confidence { get; set; }
        [ColumnName ("RiskFlag")] public bool RiskFlag { get; set; }
    }

    public class ValidationResult
    {
        public bool IsValid { get; set; } = true;
        public float Confidence { get; set; } = 0.5f;
        public bool RiskFlag { get; set; } = false;
        public string Method { get; set; } = "Unknown";
    }
}