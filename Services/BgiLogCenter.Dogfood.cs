using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

public static partial class BgiLogCenter
{
    private readonly record struct DogfoodRepairFile(string Path, TimeSpan? UtcOffset = null, long? Length = null);
    private static readonly SemaphoreSlim DogfoodRepairGate = new(1);

    private static void QueueDogfoodRepair(Entry entry, IEnumerable<DogfoodRepairFile> sources)
    {
        var state = entry.Backfill;
        var files = sources.Where(file => file.Path.Length > 0).DistinctBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        if (state.DogfoodRepairQueued || files.Length == 0) return;
        state.DogfoodRepairQueued = true;
        string account = entry.RecordAccount;
        bool Current() => IsTracked(entry) && ReferenceEquals(entry.Backfill, state) && entry.RecordAccount == account;
        _ = Task.Run(async () =>
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(BackfillState.SessionBudgetMs));
            try
            {
                foreach (var file in files)
                {
                    if (!Current() || budget.IsCancellationRequested) return;
                    string source = Path.GetFileName(file.Path);
                    if (!await RunRecordStore.NeedsDogfoodRepairAsync(account, source).ConfigureAwait(false)) continue;
                    await DogfoodRepairGate.WaitAsync(budget.Token).ConfigureAwait(false);
                    try
                    {
                        if (!Current()) return;
                        await RepairDogfoodFileAsync(entry.AccountId, account, file, Current, budget.Token).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        ApplicationLog.Write("app", $"feature=dogfood_history result={error.GetType().Name}");
                    }
                    finally { DogfoodRepairGate.Release(); }
                }
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested) { }
        });
    }

    private static async Task RepairDogfoodFileAsync(string accountId, string account, DogfoodRepairFile file,
        Func<bool> current, CancellationToken ct)
    {
        using var input = OpenLog(file.Path);
        long length = Math.Min(input.Length, file.Length ?? long.MaxValue);
        if (length <= 0) return;
        if (RunRecordStore.ReadIngestCheckpoint(accountId, file.Path) is { Offset: > 0 } checkpoint &&
            (checkpoint.Identity != BgiLogFileIdentity.Read(input) || checkpoint.Offset > length ||
             PrefixChanged(input, checkpoint.Offset, checkpoint.Fingerprint))) return;
        string fingerprint = BgiLogFileIdentity.Fingerprint(input, length);
        if (fingerprint.Length == 0) return;
        var cursor = new BgiLogReadCursor();
        var replay = new RunRecordCollector.DogfoodReplay(account, file.Path, file.UtcOffset);
        var buffer = new byte[HistorySliceBytes];
        while (cursor.Offset < length && current())
        {
            ct.ThrowIfCancellationRequested();
            long offset = cursor.Offset;
            replay.Feed(cursor.Read(input, buffer, (int)Math.Min(length - offset, buffer.Length)));
            if (cursor.Offset == offset) return;
            if (cursor.Offset < length) await Task.Delay(100, ct).ConfigureAwait(false);
        }
        if (!current() || ct.IsCancellationRequested || replay.Settlements.Count == 0 ||
            PrefixChanged(input, length, fingerprint)) return;
        await RunRecordStore.RepairDogfoodGainsAsync(Path.GetFileName(file.Path), replay.Settlements).ConfigureAwait(false);
    }
}
