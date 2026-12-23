using BinanceBotWpf.Services;
using System;
using Xunit;

namespace BinanceBotWpf.Tests
{
    public class PositionLoopGuardTests
    {
        [Fact]
        public void Phantom_AfterThreeZeroBalanceObservations()
        {
            PositionLoopGuard guard = new PositionLoopGuard ();

            Assert.False (guard.RegisterBalanceObservation ("DOGEUSDC", 0m, 63m));
            Assert.False (guard.RegisterBalanceObservation ("DOGEUSDC", 0m, 63m));
            Assert.True (guard.RegisterBalanceObservation ("DOGEUSDC", 0m, 63m));
        }

        [Fact]
        public void LockedAsset_IsNotPhantom_AndResetsCounter()
        {
            PositionLoopGuard guard = new PositionLoopGuard ();

            Assert.False (guard.RegisterBalanceObservation ("DOGEUSDC", 0m, 63m));
            Assert.False (guard.RegisterBalanceObservation ("DOGEUSDC", 0m, 63m));
            // Актив заблокирован в ордере: суммарный баланс ненулевой.
            Assert.False (guard.RegisterBalanceObservation ("DOGEUSDC", 63m, 63m));
            Assert.False (guard.RegisterBalanceObservation ("DOGEUSDC", 0m, 63m));
            Assert.False (guard.RegisterBalanceObservation ("DOGEUSDC", 0m, 63m));
            Assert.True (guard.RegisterBalanceObservation ("DOGEUSDC", 0m, 63m));
        }

        [Fact]
        public void DustBalance_CountsAsZero()
        {
            PositionLoopGuard guard = new PositionLoopGuard ();

            Assert.False (guard.RegisterBalanceObservation ("DOGEUSDC", 0.001m, 63m));
            Assert.False (guard.RegisterBalanceObservation ("DOGEUSDC", 0.001m, 63m));
            Assert.True (guard.RegisterBalanceObservation ("DOGEUSDC", 0.001m, 63m));
        }

        [Fact]
        public void CloseAttempt_CooldownBlocksRepeats()
        {
            PositionLoopGuard guard = new PositionLoopGuard ();
            DateTime start = new DateTime (2026, 12, 23, 0, 0, 0, DateTimeKind.Utc);

            Assert.True (guard.TryRegisterCloseAttempt ("DOGEUSDC", start));
            Assert.False (guard.TryRegisterCloseAttempt ("DOGEUSDC", start.AddSeconds (10)));
            Assert.False (guard.TryRegisterCloseAttempt ("DOGEUSDC", start.AddMinutes (4)));
            Assert.True (guard.TryRegisterCloseAttempt ("DOGEUSDC", start.AddMinutes (5)));
            Assert.True (guard.TryRegisterCloseAttempt ("ADAUSDC", start.AddSeconds (10)));
        }
    }
}