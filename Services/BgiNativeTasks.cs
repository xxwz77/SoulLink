using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SoulLink.Services;

/// <summary>Incremental index of named BetterGI TaskRunner runs, independent of configuration groups.</summary>
internal static class BgiNativeTasks
{
    internal const string DailyRewardTask = "领取每日奖励";
    internal const string DailyRewardCategory = "日常奖励";
    internal const string DomainTask = "自动秘境";
    internal const string ResinRewardCategory = "体力收益";
    internal enum ClaimKind { None, Commission, CommissionCompletion, Expedition, Domain }
    internal readonly record struct Claim(ClaimKind Kind, long TimeMs, long EndMs = 0);
    internal sealed record Run(string Id, string Name, long StartAtMs, long EndAtMs, IReadOnlyList<Claim> Claims);
    internal readonly record struct FileRevision(long Length, long CreatedTicks, long WrittenTicks);
    internal sealed record Archive(FileRevision Revision, string RunsJson);

    private const string Runner = "BetterGenshinImpact.GameTask.TaskRunner";
    private const string Control = "BetterGenshinImpact.GameTask.Common.TaskControl";
    private const string Dialog = "BetterGenshinImpact.GameTask.Common.Job.ChooseTalkOptionTask";
    private const string Anomaly = "BetterGenshinImpact.GameTask.AutoHoeing.Services.AnomalyDetector";
    private const string StartSuffix = "，任务启动！\"";
    private const string EndSuffix = "，任务结束\"";
    private const int BufferSize = 128 * 1024;
    private const int CacheSize = 128;
    private static readonly Dictionary<string, FileIndex> Files = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex Seconds = new(@"(?:^|[\sT])\d{1,2}:\d{2}:\d{2}\b", RegexOptions.CultureInvariant);

    internal static ClaimKind RewardKind(string action) => action switch
    {
        "每日委托奖励" => ClaimKind.Commission,
        "每日委托完成奖励" => ClaimKind.CommissionCompletion,
        "探索派遣奖励" => ClaimKind.Expedition,
        "地城通关奖励" => ClaimKind.Domain,
        _ => ClaimKind.None
    };

    private static bool IsTrackedTask(string name) => name is "合成树脂" or DailyRewardTask or DomainTask;

    internal static bool HasSeconds(string timeText) => Seconds.IsMatch(timeText);

    internal static bool IsVerifiedOtherReceipt(DailyMoraLedger.Entry entry) =>
        entry.Action == "其他" && entry.ActionId == 93 && entry.HasSeconds && entry.PullConfirmed && entry.Amount > 0;

    internal static Dictionary<int, Run> MatchRewards(IReadOnlyList<DailyMoraLedger.Entry> entries, IReadOnlyList<Run> runs)
    {
        var claimRuns = runs.Where(run => run.Claims.Count > 0).ToArray();
        var links = new Dictionary<int, Run>();
        var namedBySecond = new Dictionary<(string Uid, long Second), Run>();
        var ambiguousSeconds = new HashSet<(string Uid, long Second)>();
        var otherReceipts = new Dictionary<(string Uid, long Second), List<int>>();
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (!entry.CanAttribute) continue;
            var second = (entry.Uid, entry.Minute / 1000);
            var kind = RewardKind(entry.Action);
            if (kind == ClaimKind.None)
            {
                if (IsVerifiedOtherReceipt(entry))
                {
                    if (!otherReceipts.TryGetValue(second, out var indexes)) otherReceipts[second] = indexes = new();
                    indexes.Add(i);
                }
                continue;
            }

            long resolution = entry.HasSeconds ? 1000 : 60_000;
            long from = entry.Minute - entry.Minute % resolution, until = from + resolution;
            // Encounter-point and expedition claims can be logged in the second after the rewards post.
            long claimUntil = entry.HasSeconds && entry.PullConfirmed && kind is ClaimKind.Commission or ClaimKind.Expedition
                ? until + 1000 : until;
            var candidates = claimRuns.Where(run => run.StartAtMs < until && run.EndAtMs > from
                && run.Claims.Any(claim => claim.Kind == kind && claim.TimeMs < claimUntil
                    && Math.Max(claim.TimeMs, claim.EndMs) >= from))
                .Take(2).ToArray();
            if (candidates.Length != 1) continue;
            var match = candidates[0];
            links[i] = match;
            // An unnamed action 93 receipt needs a unique confirmed commission receipt at the same ledger second.
            if (entry.HasSeconds && entry.PullConfirmed && entry.Amount > 0
                && kind is ClaimKind.Commission or ClaimKind.CommissionCompletion
                && !namedBySecond.TryAdd(second, match)) ambiguousSeconds.Add(second);
        }
        foreach (var pair in otherReceipts)
            if (pair.Value.Count == 1 && !ambiguousSeconds.Contains(pair.Key) && namedBySecond.TryGetValue(pair.Key, out var run))
                links[pair.Value[0]] = run;
        return links;
    }

    internal static Task<IReadOnlyList<Run>> QueryDayAsync(string account, DateTime day)
        => QueryDaysAsync(account, day, 1);

    internal static async Task<IReadOnlyList<Run>> QueryDaysAsync(string account, DateTime lastDay, int days)
    {
        string exe = AccountExe(account);
        if (exe.Length == 0) return Array.Empty<Run>();
        var runs = new List<Run>();
        for (int i = days - 1; i >= 0; i--)
        {
            DateTime day = lastDay.Date.AddDays(-i);
            string path = BgiDailyLogProbe.ExpectedPath(exe, day);
            if (path.Length == 0) continue;
            var index = GetIndex(account, path, day);
            bool loaded = index.HasRead;
            var archive = loaded ? null : await RunRecordStore.QueryNativeTaskArchiveAsync(account, path).ConfigureAwait(false);
            var dayRuns = await Task.Run(() =>
            {
                lock (index)
                {
                    var completed = index.Refresh(path, archive);
                    if (index.GetArchive(day < DateTime.Today) is { } update)
                        RunRecordStore.SaveNativeTaskArchive(account, path, day, update);
                    return completed;
                }
            }).ConfigureAwait(false);
            runs.AddRange(dayRuns);
        }
        return runs;
    }

    internal static async Task<IReadOnlyList<BgiCharacterEvent>> QueryCharacterFilesAsync(
        string account, IReadOnlyList<string> files)
    {
        string exe = AccountExe(account);
        if (exe.Length == 0) return Array.Empty<BgiCharacterEvent>();
        return await Task.Run<IReadOnlyList<BgiCharacterEvent>>(() =>
        {
            var records = new List<BgiCharacterEvent>();
            foreach (string file in files)
            {
                if (!BgiLogParser.TryFileDate(file, out var day)) continue;
                string path = BgiDailyLogProbe.ExpectedPath(exe, day);
                if (!string.Equals(file, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)) continue;
                var index = GetIndex(account, path, day);
                lock (index)
                {
                    index.Refresh(path, null, readCharacters: true);
                    records.AddRange(index.CharacterEvents);
                }
            }
            return records;
        }).ConfigureAwait(false);
    }

    private static string AccountExe(string account)
    {
        string exe = BgiPathResolver.GetBoundPath(account);
        if (exe.Length == 0) return "";
        string? directory = Path.GetDirectoryName(exe);
        return App.Config.Accounts.Any(other => other != null
            && !string.Equals(other.UserName, account, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetDirectoryName(BgiPathResolver.GetBoundPath(other.UserName)), directory, StringComparison.OrdinalIgnoreCase))
            ? "" : exe;
    }

    internal static IReadOnlyList<Run> QueryFile(string path, DateTime day)
    {
        if (path.Length == 0) return Array.Empty<Run>();
        var index = GetIndex("", path, day);
        lock (index) return index.Refresh(path, null);
    }

    private static FileIndex GetIndex(string account, string path, DateTime day)
    {
        string key = account + '\u001f' + path;
        lock (Files)
        {
            if (!Files.TryGetValue(key, out var index))
            {
                if (Files.Count >= CacheSize) Files.Remove(Files.MinBy(pair => pair.Value.LastAccess).Key);
                Files.Add(key, index = new FileIndex(day, Path.GetFileName(path)));
            }
            index.LastAccess = Environment.TickCount64;
            return index;
        }
    }

    private sealed class FileIndex(DateTime day, string fileName)
    {
        private Parser _parser = new(day, fileName);
        private long _offset;
        private FileRevision? _revision, _archiveRevision;
        private bool _parserReady = true, _skippingLine, _archiveDirty;
        private IReadOnlyList<Run> _snapshot = Array.Empty<Run>();
        internal IReadOnlyList<BgiCharacterEvent> CharacterEvents { get; private set; } = Array.Empty<BgiCharacterEvent>();
        internal volatile bool HasRead;
        internal long LastAccess;

        internal IReadOnlyList<Run> Refresh(string path, Archive? archive, bool readCharacters = false)
        {
            if (!HasRead && archive != null)
            {
                try
                {
                    _snapshot = JsonSerializer.Deserialize<Run[]>(archive.RunsJson) ?? Array.Empty<Run>();
                    _revision = _archiveRevision = archive.Revision;
                    _parserReady = false;
                }
                catch (JsonException) { }
            }
            HasRead = true;
            try
            {
                var info = new FileInfo(path);
                var revision = new FileRevision(info.Length, info.CreationTimeUtc.Ticks, info.LastWriteTimeUtc.Ticks);
                if (revision == _revision && (!readCharacters || _parserReady)) return _snapshot;
                if (!_parserReady || _revision is not { } previous || revision.CreatedTicks != previous.CreatedTicks
                    || revision.Length <= previous.Length) Reset();
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    BufferSize, FileOptions.SequentialScan);
                ReadAppend(stream, revision.Length);
                _revision = revision;
                var completed = _parser.Runs.OrderBy(run => run.StartAtMs).ToArray();
                _archiveDirty |= !_snapshot.SequenceEqual(completed);
                CharacterEvents = _parser.CharacterEvents.ToArray();
                return _snapshot = completed;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return _snapshot;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _parserReady = false;
                return _snapshot;
            }
        }

        internal Archive? GetArchive(bool historical)
        {
            if (_revision is not { } revision || _archiveRevision == revision
                || (!historical && !_archiveDirty)) return null;
            _archiveRevision = revision;
            _archiveDirty = false;
            return new(revision, JsonSerializer.Serialize(_snapshot));
        }

        private void Reset()
        {
            _offset = 0;
            _revision = null;
            _parser = new Parser(day, fileName);
            _parserReady = true;
            _skippingLine = false;
        }

        private void ReadAppend(FileStream stream, long length)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                stream.Position = _offset;
                while (_offset < length)
                {
                    if (_skippingLine)
                    {
                        while (stream.Position < length)
                            if (stream.ReadByte() == '\n') { _skippingLine = false; break; }
                        _offset = stream.Position;
                        continue;
                    }
                    int read = (int)Math.Min(BufferSize, length - _offset);
                    stream.ReadExactly(buffer, 0, read);
                    int bytes = Array.LastIndexOf(buffer, (byte)'\n', read - 1, read) + 1;
                    if (bytes == 0)
                    {
                        if (read < BufferSize) break;
                        // Skip oversized lines without interpreting their suffix as a new log line.
                        _parser.ClearHeader();
                        _skippingLine = true;
                        _offset = stream.Position;
                        continue;
                    }
                    var lines = Encoding.UTF8.GetString(buffer, 0, bytes).AsSpan();
                    foreach (var range in lines.Split('\n')) _parser.Feed(lines[range]);
                    _offset += bytes;
                    stream.Position = _offset;
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
    }

    private sealed class Parser(DateTime day, string fileName)
    {
        private sealed record Open(string Name, long Start, List<Claim> Claims)
        {
            internal long CommissionDialogAt;
            internal long DomainClaimAt;
        }

        private readonly Dictionary<string, Open> _open = new(StringComparer.Ordinal);
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private string _logger = "", _context = "", _characterHeader = "";
        private long _at;
        internal List<Run> Runs { get; } = new();
        internal List<BgiCharacterEvent> CharacterEvents { get; } = new();

        internal void ClearHeader() => _logger = _characterHeader = "";

        internal void Feed(ReadOnlySpan<char> line)
        {
            line = line.Trim();
            if (line.IsEmpty) return;
            if (line.Length > 1 && (line[0] == '\ufeff' || (line[0] == '[' && char.IsAsciiDigit(line[1]))))
            {
                ReadHeader(line.TrimStart('\ufeff'));
                return;
            }
            if (_logger == Runner) ReadTask(line);
            else if (_logger.Length > 0 && _open.TryGetValue(_context, out var open))
                ReadClaim(line, open);
            if (_characterHeader.Length > 0 && BgiLogParser.TryCharacterEvent(line, out var kind, out string name)
                && BgiLogParser.TryWallTime(BgiLogParser.LineTimestamp.Match(_characterHeader), day, day, out var at))
                CharacterEvents.Add(new(new DateTimeOffset(at).ToUnixTimeMilliseconds(), fileName, kind, name, line.ToString()));
            ClearHeader();
        }

        private void ReadHeader(ReadOnlySpan<char> line)
        {
            ClearHeader();
            if (line.EndsWith(Control, StringComparison.Ordinal) || line.EndsWith(Anomaly, StringComparison.Ordinal))
                _characterHeader = line.ToString();
            string logger = line.EndsWith(Runner, StringComparison.Ordinal) ? Runner
                : line.EndsWith(Control, StringComparison.Ordinal) ? Control
                : line.EndsWith(Dialog, StringComparison.Ordinal) ? Dialog : "";
            if (logger.Length == 0 || (logger != Runner && _open.Count == 0)) return;
            var stamp = BgiLogParser.LineTimestamp.Match(line.ToString());
            if (!BgiLogParser.TryWallTime(stamp, day, day, out var at)) return;
            var context = line[stamp.Length..^logger.Length].Trim();
            _context = context.ToString();
            _at = new DateTimeOffset(at).ToUnixTimeMilliseconds();
            _logger = logger;
        }

        private void ReadTask(ReadOnlySpan<char> line)
        {
            if (!line.StartsWith("→ \"", StringComparison.Ordinal)) return;
            if (line.EndsWith(StartSuffix, StringComparison.Ordinal))
            {
                string name = line[3..^StartSuffix.Length].Trim().ToString();
                _open.Remove(_context);
                if (IsTrackedTask(name)) _open[_context] = new(name, _at, new());
            }
            else if (line.EndsWith(EndSuffix, StringComparison.Ordinal)
                && _open.TryGetValue(_context, out var open)
                && line[3..^EndSuffix.Length].Trim().SequenceEqual(open.Name.AsSpan()))
            {
                _open.Remove(_context);
                if (_at <= open.Start) return;
                string id = $"native:{open.Start}:{_context}:{open.Name}";
                if (_seen.Add(id)) Runs.Add(new(id, open.Name, open.Start, _at, open.Claims.ToArray()));
            }
            else if (line.SequenceEqual("→ \"任务启动！\"".AsSpan())
                || line.SequenceEqual("→ \"任务结束\"".AsSpan()))
                _open.Remove(_context);
        }

        private void ReadClaim(ReadOnlySpan<char> line, Open open)
        {
            if (open.Name == DomainTask)
            {
                if (_logger != Control) return;
                if (line.SequenceEqual("自动秘境：\"5. 领取奖励\"".AsSpan())) open.DomainClaimAt = _at;
                else if (open.DomainClaimAt > 0 && _at - open.DomainClaimAt is >= 0 and <= 15_000
                    && line.StartsWith("\"自动秘境\"：使用 \"", StringComparison.Ordinal)
                    && line.Contains("树脂\"", StringComparison.Ordinal))
                {
                    // The attempt is logged before the click. Keep the short confirmed award interval.
                    open.Claims.Add(new(ClaimKind.Domain, open.DomainClaimAt, _at + 5000));
                    open.DomainClaimAt = 0;
                }
                return;
            }
            if (open.Name != DailyRewardTask) return;
            if (_logger == Dialog && line.SequenceEqual("对话选项：\"领取「每日委托」奖励\"".AsSpan()))
                open.CommissionDialogAt = _at;
            else if (_logger == Control)
            {
                if (line.SequenceEqual("\"历练点：\"领取长效历练点奖励".AsSpan()))
                    open.Claims.Add(new(ClaimKind.Commission, _at));
                else if (line.SequenceEqual("▶ \"领取『每日委托』奖励！\"".AsSpan()))
                {
                    open.Claims.Add(new(ClaimKind.CommissionCompletion, _at));
                    if (open.CommissionDialogAt > 0 && _at - open.CommissionDialogAt is >= 0 and <= 2000)
                        open.Claims.Add(new(ClaimKind.CommissionCompletion, open.CommissionDialogAt));
                    open.CommissionDialogAt = 0;
                }
                else if (line.SequenceEqual("探索派遣：\"全部领取\"".AsSpan()))
                    open.Claims.Add(new(ClaimKind.Expedition, _at));
            }
        }
    }
}
