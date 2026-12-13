using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static class BgiGroupWrite
{
    internal enum Result { Verified, GuardLost, InvalidGroup, ChangedBeforeWrite, ChangedAfterWrite, Busy }

    // BetterGI may flush a final save while exiting. Never reuse a patch made against an older snapshot.
    internal static async Task<(Result Status, byte[] Bytes)> PrepareAsync(string file,
        Func<byte[], byte[]?> updateFields, Func<bool> canWrite, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            if (attempt > 0) await Task.Delay(150 * attempt, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!canWrite()) return (Result.GuardLost, []);
            try
            {
                byte[] before = File.ReadAllBytes(file);
                if (updateFields(before) is not { } updated) return (Result.InvalidGroup, []);
                var result = Replace(file, before, updated, canWrite);
                if (result == Result.Verified) return (result, updated);
                if (result == Result.GuardLost || attempt >= 2) return (result, []);
            }
            catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33)
            {
                if (attempt >= 2) return (Result.Busy, []);
            }
        }
    }

    internal static Result Replace(string file, byte[] before, byte[] updated, Func<bool> canWrite)
    {
        if (!canWrite()) return Result.GuardLost;
        if (ReferenceEquals(before, updated))
            return before.AsSpan().SequenceEqual(File.ReadAllBytes(file)) ? Result.Verified : Result.ChangedBeforeWrite;
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(updated);
                stream.Flush(flushToDisk: true);
            }
            if (!canWrite()) return Result.GuardLost;
            if (!before.AsSpan().SequenceEqual(File.ReadAllBytes(file))) return Result.ChangedBeforeWrite;
            File.Replace(temp, file, null);
            if (!canWrite()) return Result.GuardLost;
            return updated.AsSpan().SequenceEqual(File.ReadAllBytes(file)) ? Result.Verified : Result.ChangedAfterWrite;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
