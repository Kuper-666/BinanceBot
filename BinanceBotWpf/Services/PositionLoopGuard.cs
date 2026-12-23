using System;
using System.Collections.Concurrent;

namespace BinanceBotWpf.Services
{
    /// <summary>
    /// Защита от зацикливания на фантомной позиции: актив уже продан вручную
    /// или ордер исполнился вне бота, а позиция осталась в учёте. Без этой
    /// защиты ProtectorLoop каждые 10 секунд пытается закрыть позицию,
    /// которой на бирже нет (инцидент DOGEUSDC 22-23.12.2026).
    /// </summary>
    public class PositionLoopGuard
    {
        public const int PhantomObservationsRequired = 3;
        public static readonly TimeSpan CloseAttemptCooldown = TimeSpan.FromMinutes (5);

        private readonly ConcurrentDictionary<string, int> _zeroBalanceObservations = new ();
        private readonly ConcurrentDictionary<string, DateTime> _lastCloseAttempt = new ();

        /// <summary>
        /// Регистрирует суммарный баланс актива (free + locked + Earn).
        /// Возвращает true, когда баланс почти нулевой несколько проверок
        /// подряд и позицию можно снимать из учёта как фантомную. Актив,
        /// заблокированный в ордере, даёт ненулевой суммарный баланс и
        /// фантомом не считается.
        /// </summary>
        public bool RegisterBalanceObservation(string symbol, decimal totalBalance, decimal positionQuantity)
        {
            decimal dustThreshold = Math.Max (0.000001m, positionQuantity * 0.01m);
            if (totalBalance > dustThreshold)
            {
                _zeroBalanceObservations.TryRemove (symbol, out int _);
                return false;
            }

            int count = _zeroBalanceObservations.AddOrUpdate (symbol, 1, (string key, int old) => old + 1);
            return count >= PhantomObservationsRequired;
        }

        /// <summary>
        /// Разрешает попытку закрытия не чаще раза в кулдаун на символ:
        /// неудачное закрытие (нет актива, пыль ниже MIN_NOTIONAL) не должно
        /// повторяться каждые 10 секунд и заливать лог.
        /// </summary>
        public bool TryRegisterCloseAttempt(string symbol, DateTime utcNow)
        {
            if (_lastCloseAttempt.TryGetValue (symbol, out DateTime last) && utcNow - last < CloseAttemptCooldown)
                return false;

            _lastCloseAttempt[symbol] = utcNow;
            return true;
        }

        public void Forget(string symbol)
        {
            _zeroBalanceObservations.TryRemove (symbol, out int _);
            _lastCloseAttempt.TryRemove (symbol, out DateTime _);
        }
    }
}