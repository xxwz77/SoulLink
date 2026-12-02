using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services
{
    public static class MiyousheHost
    {
        internal static readonly SemaphoreSlim ScheduledWork = new(1, 1);
        private static readonly Dictionary<(string Account, string Uid), long?> LastLedgerPull = new();
        private static readonly object LedgerLock = new();

        internal static int LedgerIntervalHours(int minutes)
            => minutes >= 60 && minutes <= 360 && minutes % 60 == 0 ? minutes / 60 : 1;

        internal static async Task<long?> LastLedgerAttemptTickAsync(string account, string uid, CancellationToken ct)
        {
            var key = (account, uid);
            lock (LedgerLock)
            {
                if (LastLedgerPull.TryGetValue(key, out var cached)) return cached;
            }

            long? stored = await MiyousheStore.Shared.LatestPullStartAsync(account, uid, ct).ConfigureAwait(false);
            lock (LedgerLock)
            {
                if (LastLedgerPull.TryGetValue(key, out var cached)) return cached;
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long? last = stored is long at && at <= now ? Environment.TickCount64 - (now - at) : null;
                LastLedgerPull[key] = last;
                return last;
            }
        }

        internal static void NoteLedgerAttempt(string account, string uid, long startedTick)
        {
            var key = (account, uid);
            lock (LedgerLock)
            {
                if (!LastLedgerPull.TryGetValue(key, out var last) || last == null || startedTick > last)
                    LastLedgerPull[key] = startedTick;
            }
        }

        internal static void ResetTestState()
        {
            lock (LedgerLock) LastLedgerPull.Clear();
        }
    }
}
