using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;

namespace SoulLink.Agent;

internal sealed class LanAgentLogFeed(LanAgentConfiguration config, LanAgentConnection connection)
{
    private const int ChunkBytes = 128 * 1024;
    private const int FilesPerPass = 8;
    private const int DiscoveryIntervalMs = 5000;
    private const int IdleRecheckMs = 5 * 60 * 1000;

    private sealed record LogicalFile(string Name, string Path, DateTime Day, int Sequence,
        DateTime Created, DateTime Written, long Length);

    private sealed record Checkpoint(string Identity, string Source, long CheckedOffset, string Fingerprint);

    private sealed class Feed(LogicalFile file)
    {
        internal LogicalFile File = file;
        internal Checkpoint Saved;
        internal long? RemoteOffset;
        internal long ReadyAt;
        internal int Failures;
    }

    private readonly LanAgentStatus _status = new(config.StateDirectory, "日志状态.txt");
    private readonly byte[] _buffer = new byte[ChunkBytes];
    private List<Feed> _feeds = [];
    private int _nextFeed;

    internal async Task RunAsync(CancellationToken ct)
    {
        if (config.LogDirectory.Length == 0)
        {
            _status.Set("未配置 bgiLogDirectory，暂未采集 BGI 日志。");
            return;
        }
        string checkpoints = Path.Combine(config.StateDirectory, "logs");
        Directory.CreateDirectory(checkpoints);
        long nextDiscovery = 0;
        int networkDelay = 1;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            long now = Environment.TickCount64;
            if (now >= nextDiscovery)
            {
                nextDiscovery = now + DiscoveryIntervalMs;
                try { Discover(now); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    _status.Set("暂时无法读取 BGI 日志目录。" + ex.Message);
                    await Task.Delay(DiscoveryIntervalMs, ct).ConfigureAwait(false);
                    continue;
                }
                if (_feeds.Count == 0) _status.Set("正在等待 BGI 日志文件。");
            }

            bool progress = false;
            bool failed = false;
            int attempts = 0;
            for (int i = 0; i < _feeds.Count && attempts < FilesPerPass; i++)
            {
                Feed feed = _feeds[_nextFeed];
                _nextFeed = (_nextFeed + 1) % _feeds.Count;
                if (feed.ReadyAt > now) continue;
                attempts++;
                try
                {
                    if (await SendChunkAsync(feed, checkpoints, ct).ConfigureAwait(false))
                    {
                        progress = true;
                    }
                    else
                    {
                        feed.ReadyAt = now + IdleRecheckMs;
                    }
                    feed.Failures = 0;
                    networkDelay = 1;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && LanAgentStatus.IsRecoverable(ex)
                    && !LanAgentStatus.IsAuthenticationFailure(ex))
                {
                    failed = true;
                    feed.RemoteOffset = null;
                    _status.Set("暂时未能同步 " + feed.File.Name + "。" + LanAgentStatus.Detail(ex));
                    if (IsConnectionFailure(ex))
                    {
                        await Task.Delay(TimeSpan.FromSeconds(networkDelay), ct).ConfigureAwait(false);
                        networkDelay = Math.Min(networkDelay * 2, 30);
                        break;
                    }
                    feed.Failures = Math.Min(feed.Failures + 1, 5);
                    feed.ReadyAt = now + (1000 << feed.Failures);
                }
            }
            if (attempts > 0 && !failed)
                _status.Set(progress ? "正在向 A 端同步 BGI 日志。" : "BGI 日志保持同步，等待新增内容。");
            await Task.Delay(progress ? 250 : 1000, ct).ConfigureAwait(false);
        }
    }

    private void Discover(long now)
    {
        LanAgentConfiguration.VerifyLocalPath(config.LogDirectory);
        string previousNext = _feeds.Count == 0 ? null : _feeds[_nextFeed].File.Name;
        var previous = _feeds.ToDictionary(feed => feed.File.Name, StringComparer.OrdinalIgnoreCase);
        var found = new List<Feed>();
        DateTime utcToday = DateTime.UtcNow.Date;
        var enumeration = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (var info in new DirectoryInfo(config.LogDirectory).EnumerateFiles(LanBgiLogName.SearchPattern, enumeration))
        {
            if (!LanBgiLogName.TryParse(info.Name, out var day, out int sequence) || !LanBgiLogName.IsTransferDate(day, utcToday)) continue;
            var file = new LogicalFile(info.Name.ToLowerInvariant(), info.FullName, day, sequence,
                info.CreationTimeUtc, info.LastWriteTimeUtc, info.Length);
            if (!previous.TryGetValue(file.Name, out var feed)) feed = new Feed(file);
            if (feed.File != file)
            {
                feed.File = file;
                if (feed.Failures == 0) feed.ReadyAt = now;
            }
            found.Add(feed);
        }

        _feeds = found.OrderBy(feed => feed.File.Day).ThenBy(feed => feed.File.Sequence)
            .ThenBy(feed => feed.File.Name, StringComparer.Ordinal).ToList();
        _nextFeed = Math.Max(0, _feeds.FindIndex(feed => feed.File.Name == previousNext));
    }

    private async Task<bool> SendChunkAsync(Feed feed, string checkpoints, CancellationToken ct)
    {
        var file = feed.File;
        LanAgentConfiguration.VerifyLocalPath(file.Path);
        using var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096, FileOptions.Asynchronous);
        long length = input.Length;
        if (length == 0) return false;
        string identity = $"{BgiLogFileIdentity.Read(input)}-{File.GetCreationTimeUtc(input.SafeFileHandle).Ticks:X16}";
        string checkpointPath = Path.Combine(checkpoints, file.Name + ".json");
        feed.Saved ??= LanAgentState.Read<Checkpoint>(checkpointPath);

        if (feed.Saved == null || feed.Saved.Identity != identity)
        {
            // Only a hash of the physical identity is shared with the receiver.
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
            Save(new Checkpoint(identity, Convert.ToHexString(hash.AsSpan(0, 16)), 0, ""));
            feed.RemoteOffset = null;
        }
        else if (feed.Saved.CheckedOffset > length || BgiLogFileIdentity.Fingerprint(input, feed.Saved.CheckedOffset) != feed.Saved.Fingerprint)
        {
            // A file can be truncated and rewritten while retaining its physical ID.
            NewGeneration();
        }

        if (!Guid.TryParseExact(feed.Saved.Source, "N", out _)) throw new InvalidDataException("本地日志记录的来源编号无效。");
        long offset = feed.RemoteOffset ??= await connection.GetCursorAsync(file.Name, feed.Saved.Source, ct).ConfigureAwait(false);
        if (offset > length)
        {
            NewGeneration();
            offset = feed.RemoteOffset ??= await connection.GetCursorAsync(file.Name, feed.Saved.Source, ct).ConfigureAwait(false);
        }
        if (offset < 0 || offset > length) throw new InvalidDataException("A 端返回的日志游标超出文件范围。");
        if (offset == length) return false;

        input.Position = offset;
        int count = await input.ReadAtLeastAsync(_buffer.AsMemory(), (int)Math.Min(ChunkBytes, length - offset),
            throwOnEndOfStream: false, ct).ConfigureAwait(false);
        if (count == 0) return false;
        long end = offset + count;
        string fingerprint = BgiLogFileIdentity.Fingerprint(input, end);
        if (fingerprint.Length == 0) return false;
        Save(new Checkpoint(identity, feed.Saved.Source, end, fingerprint));

        int utcOffsetMinutes = (int)TimeZoneInfo.Local.GetUtcOffset(file.Day.AddHours(12)).TotalMinutes;
        long acknowledged = await connection.UploadAsync(file.Name, feed.Saved.Source, offset, utcOffsetMinutes, _buffer, count, ct)
            .ConfigureAwait(false);
        if (acknowledged != end) throw new InvalidDataException("A 端确认的日志游标与本次上传不一致。");
        feed.RemoteOffset = acknowledged;
        return true;

        void Save(Checkpoint value)
        {
            if (feed.Saved == value) return;
            LanAgentState.Write(checkpointPath, value);
            feed.Saved = value;
        }

        void NewGeneration()
        {
            Save(new Checkpoint(identity, Guid.NewGuid().ToString("N").ToUpperInvariant(), 0, ""));
            feed.RemoteOffset = null;
        }
    }

    private static bool IsConnectionFailure(Exception error) => error is OperationCanceledException
        || error is HttpRequestException { StatusCode: null or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable };
}
