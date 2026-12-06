using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

internal static class LanAgentLogs
{
    internal const int MaxChunkBytes = 128 * 1024;
    private const long MaxAccountBytes = 16L * 1024 * 1024 * 1024;
    private const int MaxGenerations = 4096;
    private static readonly ConcurrentDictionary<string, AccountCache> Accounts = new(StringComparer.OrdinalIgnoreCase);

    internal sealed record LogFile(string Path, DateTime Day, int Sequence, TimeSpan UtcOffset, long Length);
    internal sealed record LogSnapshot(IReadOnlyList<LogFile> Files);

    internal static string RecordAccount(string accountId) => "lan:" + accountId.ToUpperInvariant();

    internal static string RecordAccountFor(Account account) => AccountScope.UsesLocalDelivery(account)
        ? account.UserName : RecordAccount(account.Id);

    private sealed class AccountCache(string directory)
    {
        internal readonly string Directory = directory;
        internal readonly SemaphoreSlim WriteGate = new(1, 1);
        internal readonly Dictionary<(string Name, string Source), StoredFile> Sources = new();
        internal LogSnapshot Snapshot = new(Array.Empty<LogFile>());
        internal bool Loaded;
        internal long Bytes;
        internal int NextGeneration = 1;
        internal DateTime LastPruneDay;
    }

    private sealed record StoredFile(string Directory, int Order, LogFile File);

    public static long ReadOffset(string accountId, string file, string source)
    {
        var key = ValidateSource(file, source, out var day, out _);
        var cache = GetAccount(accountId);
        cache.WriteGate.Wait();
        try
        {
            Load(cache);
            CheckRetention(day);
            return cache.Sources.GetValueOrDefault(key)?.File.Length ?? 0;
        }
        finally { cache.WriteGate.Release(); }
    }

    public static async Task<long> AppendAsync(string accountId, string file, string source, long offset,
        int utcOffsetMinutes, ReadOnlyMemory<byte> body, CancellationToken cancellation)
    {
        var key = ValidateSource(file, source, out var day, out int sequence);
        if (offset < 0 || body.IsEmpty || body.Length > MaxChunkBytes || utcOffsetMinutes is < -840 or > 840)
            throw new ArgumentException("无效的日志分片。");

        var cache = GetAccount(accountId);
        await cache.WriteGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            Load(cache);
            CheckRetention(day);
            Prune(cache);
            cancellation.ThrowIfCancellationRequested();
            if (!cache.Sources.TryGetValue(key, out var stored))
            {
                if (offset != 0) return 0;
                EnsureCapacity(cache, body.Length, newFile: true);
                EnsureDirectory(Path.GetDirectoryName(cache.Directory)!);
                EnsureDirectory(cache.Directory);
                int order = cache.NextGeneration++;
                string dir = Path.Combine(cache.Directory, $"{order:D8}-{key.Source}-{utcOffsetMinutes + 840:D4}");
                EnsureDirectory(dir);
                var log = new LogFile(Path.Combine(dir, key.Name), day, sequence, TimeSpan.FromMinutes(utcOffsetMinutes), 0);
                cache.Sources[key] = stored = new StoredFile(dir, order, log);
            }
            else if (stored.File.UtcOffset != TimeSpan.FromMinutes(utcOffsetMinutes))
                throw new ArgumentException("日志来源的时区偏移已变更。");

            long committed = stored.File.Length;
            if (offset > committed) return committed;
            RejectReparsePoint(Path.GetDirectoryName(cache.Directory)!);
            RejectReparsePoint(cache.Directory);
            RejectReparsePoint(stored.Directory);
            RejectReparsePoint(stored.File.Path);
            if (offset < committed)
            {
                VerifyReplay(stored.File.Path, offset, body.Span[..(int)Math.Min(committed - offset, body.Length)]);
                return committed;
            }

            EnsureCapacity(cache, body.Length, newFile: false);
            using var stream = new FileStream(stored.File.Path, FileMode.OpenOrCreate, FileAccess.Write,
                FileShare.Read | FileShare.Delete, 1, FileOptions.Asynchronous);
            if (stream.Length != committed) throw new IOException("日志缓存的文件长度发生变化。");
            stream.Position = committed;
            try
            {
                // Complete an accepted write even if the connection drops. A retry resumes at the
                // durable file length. Readers frame complete lines, including after a power loss.
                await stream.WriteAsync(body, CancellationToken.None).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            catch
            {
                try
                {
                    stream.SetLength(committed);
                    stream.Flush(flushToDisk: true);
                }
                catch (IOException) { Volatile.Write(ref cache.Loaded, false); }
                throw;
            }
            long length = stream.Length;
            cache.Bytes += length - committed;
            cache.Sources[key] = stored with { File = stored.File with { Length = length } };
            Publish(cache);
            return length;
        }
        finally { cache.WriteGate.Release(); }
    }

    internal static LogSnapshot Snapshot(string accountId)
    {
        var cache = GetAccount(accountId);
        if ((!Volatile.Read(ref cache.Loaded) || cache.LastPruneDay != OldestDay) && cache.WriteGate.Wait(0))
        {
            try { Load(cache); Prune(cache); }
            finally { cache.WriteGate.Release(); }
        }
        return Volatile.Read(ref cache.Snapshot);
    }

    private static AccountCache GetAccount(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId) || accountId.Length > 128)
            throw new ArgumentException("无效的账号标识。", nameof(accountId));
        return Accounts.GetOrAdd(accountId, static id => new AccountCache(Path.Combine(AppIdentity.DataDir, "lan-bgi-logs",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id.ToUpperInvariant()))))));
    }

    private static void VerifyReplay(string path, long offset, ReadOnlySpan<byte> prefix)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
        stream.Position = offset;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(prefix.Length);
        try
        {
            stream.ReadExactly(buffer.AsSpan(0, prefix.Length));
            if (!prefix.SequenceEqual(buffer.AsSpan(0, prefix.Length)))
                throw new ArgumentException("重试分片与已提交的日志内容不符。");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static (string Name, string Source) ValidateSource(string file, string source, out DateTime day, out int sequence)
    {
        if (!LanBgiLogName.TryParse(file, out day, out sequence) || file.Length > 48 || day.Year is < 2000 or > 2999)
            throw new ArgumentException("无效的 BGI 日志文件名。", nameof(file));
        if (source == null || source.Length != 32 || !source.All(char.IsAsciiHexDigit))
            throw new ArgumentException("无效的日志来源标识。", nameof(source));
        return (file.ToLowerInvariant(), source.ToUpperInvariant());
    }

    private static DateTime OldestDay => LanBgiLogName.RetainedFrom(DateTime.UtcNow);

    private static void CheckRetention(DateTime day)
    {
        if (!LanBgiLogName.IsTransferDate(day, DateTime.UtcNow))
            throw new ArgumentException("日志日期超出局域网接收范围。");
    }

    private static void Load(AccountCache cache)
    {
        if (cache.Loaded) return;
        RejectReparsePoint(Path.GetDirectoryName(cache.Directory)!);
        RejectReparsePoint(cache.Directory);
        if (Directory.Exists(cache.Directory))
        {
            cache.Bytes = 0;
            cache.Sources.Clear();
            foreach (var dir in Directory.EnumerateDirectories(cache.Directory))
            {
                RejectReparsePoint(dir);
                var parts = Path.GetFileName(dir).Split('-');
                if (parts.Length != 3 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int order)
                    || order <= 0 || parts[1].Length != 32 || !parts[1].All(char.IsAsciiHexDigit)
                    || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int encodedOffset)
                    || encodedOffset is < 0 or > 1680) continue;

                cache.NextGeneration = Math.Max(cache.NextGeneration, order + 1);
                foreach (string path in Directory.EnumerateFiles(dir, LanBgiLogName.SearchPattern))
                {
                    RejectReparsePoint(path);
                    string name = Path.GetFileName(path).ToLowerInvariant();
                    if (!LanBgiLogName.TryParse(name, out var day, out int sequence)) continue;
                    long length = new FileInfo(path).Length;
                    var file = new LogFile(path, day, sequence, TimeSpan.FromMinutes(encodedOffset - 840), length);
                    cache.Sources[(name, parts[1].ToUpperInvariant())] = new StoredFile(dir, order, file);
                    cache.Bytes += length;
                }
            }
        }
        Prune(cache);
        Publish(cache);
        Volatile.Write(ref cache.Loaded, true);
    }

    private static void EnsureCapacity(AccountCache cache, int bytes, bool newFile)
    {
        if (cache.Bytes > MaxAccountBytes - bytes || newFile && cache.Sources.Count >= MaxGenerations)
            throw new IOException("该账号的局域网日志缓存已满。");
    }

    private static void Prune(AccountCache cache)
    {
        DateTime cutoff = OldestDay;
        if (cache.LastPruneDay == cutoff) return;
        RejectReparsePoint(Path.GetDirectoryName(cache.Directory)!);
        RejectReparsePoint(cache.Directory);
        foreach (var item in cache.Sources.Where(item => item.Value.File.Day < cutoff).ToArray())
        {
            var stored = item.Value;
            try
            {
                RejectReparsePoint(stored.Directory);
                RejectReparsePoint(stored.File.Path);
                File.Delete(stored.File.Path);
                cache.Sources.Remove(item.Key);
                cache.Bytes -= stored.File.Length;
                Directory.Delete(stored.Directory);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        cache.LastPruneDay = cutoff;
        Publish(cache);
    }

    private static void Publish(AccountCache cache)
    {
        var files = cache.Sources.Values.Where(stored => stored.File.Length > 0)
            .OrderBy(stored => stored.File.Day).ThenBy(stored => stored.File.Sequence).ThenBy(stored => stored.Order)
            .Select(stored => stored.File).ToArray();
        Volatile.Write(ref cache.Snapshot, new LogSnapshot(files));
    }

    private static void EnsureDirectory(string path)
    {
        Directory.CreateDirectory(path);
        RejectReparsePoint(path);
    }

    private static void RejectReparsePoint(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("局域网日志缓存不允许重解析点。");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }
}
