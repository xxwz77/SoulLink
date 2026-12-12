#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

/// <summary>Writes SoulLink diagnostics to the local calendar day under the program's LOG directory.</summary>
public static class ApplicationLog
{
    internal const string AgentRootEnvironmentVariable = "SOULLINK_APP_LOG_DIRECTORY";
    internal const string AgentHostEnvironmentVariable = "SOULLINK_APP_LOG_HOST_PID";
    private const string DayFormat = "yyyy-MM-dd";
    private const string TimestampFormat = "yyyy-MM-dd HH:mm:ss.fff zzz";
    private const int TimestampLength = 30;
    private const string RecordIndent = "    ";
    private const string FilePrefix = "SoulLink.";
    private const string Marker = ".soullink-log-directory";
    private const long MaxBytes = 5L * 1024 * 1024;
    private const int MaxLineLength = 32 * 1024;
    private static readonly (string English, string Chinese)[] Categories =
    [
        ("Application", "主程序"),
        ("Remote Desktop", "远程桌面"),
        ("Session Agents", "会话代理"),
        ("BetterGI and Automation", "BetterGI 与自动化"),
        ("Network and Streaming", "网络与串流"),
        ("Multiplayer", "联机"),
        ("Updates and Tools", "更新与工具"),
    ];
    private static readonly bool UseChinese = CultureInfo.InstalledUICulture.TwoLetterISOLanguageName == "zh";
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private static readonly object Disk = new();
    private static readonly BlockingCollection<Record> Queue = new(1024);
    private static long _dropped;
    private static readonly Lazy<Task> Worker = new(StartWorker);
    private static readonly Dictionary<string, (long Length, DateTime Modified, string Destination)> Imported = new(StringComparer.OrdinalIgnoreCase);
    private static string _programDirectory = Path.GetDirectoryName(Environment.ProcessPath) is { } exeDir
        && !string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase)
        ? exeDir : AppContext.BaseDirectory;
    private static string? _preferredRoot;
    private static string? _processRole;
    private static string? _processSession;
    private static string? _root;
    private static DateOnly? _prunedOn;
    private static int _flushed;

    private sealed record Record(DateTimeOffset Time, string Component, string Message, string? Session, uint ProcessId);
    internal sealed record AgentLine(DateTimeOffset Time, string Component, string Message, string? Session, string Root);
    internal sealed record AgentLogFile(string Path, string ArchiveName, bool Grouped);
    internal static event Action<AgentLine>? AgentLineWrittenOutsideHost;

    public static string RootDirectory
    {
        get
        {
            if (Volatile.Read(ref _root) is { } existing) return existing;
            lock (Disk) return ResolveRoot();
        }
    }

    /// <summary>Sets the installation directory for a separately launched component before its first write.</summary>
    public static void Configure(string programDirectory)
    {
        if (string.IsNullOrWhiteSpace(programDirectory)) return;
        lock (Disk)
        {
            _programDirectory = Path.GetFullPath(programDirectory);
            _preferredRoot = null;
            _root = null;
            _prunedOn = null;
            Imported.Clear();
        }
    }

    internal static void ConfigureProcess(string role, bool useHostRoot = false)
    {
        lock (Disk)
        {
            _processRole = SafeName(role);
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            _processSession = SessionName(process.SessionId);
            if (!useHostRoot || process.SessionId == 0) return;
            try
            {
                string? root = Environment.GetEnvironmentVariable(AgentRootEnvironmentVariable);
                if (!string.IsNullOrWhiteSpace(root) && Path.IsPathFullyQualified(root))
                    _preferredRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            }
            catch (Exception ex) when (IsFileError(ex)) { }
        }
    }

    public static void Write(string component, string message, string? session = null)
        => WriteAt(DateTimeOffset.Now, component, message, session);

    internal static void WriteAt(DateTimeOffset time, string component, string message, string? session = null)
        => Enqueue(CreateRecord(time, component, message, session, (uint)Environment.ProcessId));

    internal static void WriteAgentAt(DateTimeOffset time, string component, string message, int session, uint peerProcessId)
        => Enqueue(CreateRecord(time, component, message, SessionName(session), peerProcessId));

    private static void Enqueue(Record record)
    {
        try
        {
            _ = Worker.Value;
            if (!Queue.TryAdd(record)) Interlocked.Increment(ref _dropped);
        }
        catch (InvalidOperationException) { }
    }

    internal static void WriteCritical(string component, string message, string? session = null)
        => Append(CreateRecord(DateTimeOffset.Now, component, message, session, (uint)Environment.ProcessId));

    internal static void Maintain(string? engineInstallation = null)
    {
        lock (Disk)
        {
            try
            {
                var today = DateOnly.FromDateTime(DateTime.Today);
                string root = ResolveRoot();
                PruneOnce(root, today);
                string programLog = Path.Combine(_programDirectory, "LOG");
                ImportSnapshots(programLog, root, today, "installation-", engineOnly: false);
                if (!string.IsNullOrWhiteSpace(engineInstallation))
                {
                    string engineLog = Path.Combine(engineInstallation, "LOG");
                    if (!string.Equals(engineLog, programLog, StringComparison.OrdinalIgnoreCase))
                        ImportSnapshots(engineLog, root, today, "windows-", engineOnly: true);
                }
            }
            catch (Exception ex) when (IsFileError(ex)) { }
        }
    }

    internal static void Flush()
    {
        if (!Worker.IsValueCreated || Interlocked.Exchange(ref _flushed, 1) != 0) return;
        Queue.CompleteAdding();
        try { Worker.Value.Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { }
    }

    private static Task StartWorker()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
        return Task.Run(() =>
        {
            var writer = new CompactWriter();
            while (!Queue.IsCompleted)
            {
                if (Queue.TryTake(out var record, writer.WaitMilliseconds)) writer.Accept(record);
                writer.FlushDue(Queue.IsCompleted);
                long lost = Interlocked.Exchange(ref _dropped, 0);
                if (lost != 0) Append(CreateRecord(DateTimeOffset.Now, "app",
                    $"诊断日志写入繁忙，跳过 {lost} 条普通记录。请检查磁盘空间和写入速度。", null, (uint)Environment.ProcessId));
            }
            writer.FlushDue(true);
        });
    }

    // One reader owns these counters. Critical records bypass it and are always written.
    private sealed class CompactWriter
    {
        private sealed class Burst(Record first)
        {
            public readonly Record First = first;
            public readonly long Deadline = Environment.TickCount64 + 30_000;
            public DateTimeOffset Last = first.Time;
            public int Repeats;
        }

        private readonly Dictionary<(string, string?, uint), Burst> _streams = new();
        private long _next = long.MaxValue;
        public int WaitMilliseconds => _next == long.MaxValue ? Timeout.Infinite :
            (int)Math.Clamp(_next - Environment.TickCount64, 0, 30_000);

        public void Accept(Record line)
        {
            var key = (line.Component, line.Session, line.ProcessId);
            bool compact = line.Message.Length <= 4096 && !line.Message.Contains("[coop-dogfood]", StringComparison.Ordinal);
            if (_streams.TryGetValue(key, out var burst))
            {
                if (compact && burst.First.Message == line.Message && burst.First.Time.Date == line.Time.Date &&
                    line.Time >= burst.Last && line.Time - burst.First.Time < TimeSpan.FromSeconds(30) &&
                    Environment.TickCount64 < burst.Deadline)
                {
                    burst.Last = line.Time;
                    burst.Repeats++;
                    return;
                }
                Summary(burst);
                _streams.Remove(key);
            }
            Append(line);
            if (!compact || _streams.Count >= 128) return;
            var next = new Burst(line);
            _streams[key] = next;
            _next = Math.Min(_next, next.Deadline);
        }

        public void FlushDue(bool all)
        {
            long now = Environment.TickCount64;
            if (!all && now < _next) return;
            _next = long.MaxValue;
            foreach (var pair in _streams)
            {
                var burst = pair.Value;
                if (all || now >= burst.Deadline)
                {
                    Summary(burst);
                    _streams.Remove(pair.Key);
                }
                else _next = Math.Min(_next, burst.Deadline);
            }
        }

        private static void Summary(Burst burst)
        {
            if (burst.Repeats == 0) return;
            Append(burst.First with { Time = burst.Last,
                Message = $"相同记录共 {burst.Repeats + 1} 次，首次 {burst.First.Time:HH:mm:ss.fff}，最近 {burst.Last:HH:mm:ss.fff}。" });
        }
    }

    private static Record CreateRecord(DateTimeOffset time, string component, string message, string? session, uint processId)
    {
        message ??= "";
        if (message.Length > MaxLineLength) message = message[..MaxLineLength] + " [已截断]";
        var fileComponent = _processRole is { } role ? role + "-" + SafeName(component) : SafeName(component);
        return new(time.ToLocalTime(), fileComponent, message, session is null ? _processSession : SafeName(session), processId);
    }

    private static string SessionName(int session) => "session-" + session.ToString(CultureInfo.InvariantCulture);

    private static string ProcessHeader(uint pid) => " [PID " + pid.ToString(CultureInfo.InvariantCulture) + "] ";

    private static (string English, string Chinese) CategoryFor(string component) => component switch
    {
        "broker-setup" or "updater" or "watchdog" or "taskedit" or "rescue" => Categories[6],
        "rdp" or "input-trace" or "overlay-window" or "shield-trace" => Categories[1],
        "bgi" or "run-record-close" => Categories[3],
        "lan" or "relay" or "web-error" or "h264-encoder" or "mf-encoder" => Categories[4],
        "mojan" or "mojang" => Categories[5],
        _ when component.StartsWith("agent-", StringComparison.Ordinal) || component.StartsWith("broker-", StringComparison.Ordinal)
            || component.StartsWith("system-launcher-", StringComparison.Ordinal) => Categories[2],
        _ when component.StartsWith("rdp-", StringComparison.Ordinal) => Categories[1],
        _ when component.StartsWith("bgi-", StringComparison.Ordinal) => Categories[3],
        _ when component.StartsWith("mojan-", StringComparison.Ordinal) || component.StartsWith("mojang-", StringComparison.Ordinal)
            => Categories[5],
        _ => Categories[0],
    };

    private static string SafeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "app";
        const int maxLength = 64;
        if (name.Length <= maxLength && name.AsSpan().IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789_-".AsSpan()) < 0)
            return name;

        var result = new StringBuilder(Math.Min(name.Length, maxLength));
        bool changed = false;
        foreach (Rune character in name.EnumerateRunes())
        {
            if (result.Length + character.Utf16SequenceLength > maxLength)
            {
                changed = true;
                break;
            }

            if (Rune.IsLetterOrDigit(character) || character.Value is '-' or '_'
                || Rune.GetUnicodeCategory(character) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                    or UnicodeCategory.EnclosingMark)
            {
                var lower = Rune.ToLowerInvariant(character);
                if (lower.IsAscii) result.Append((char)lower.Value);
                else result.Append(lower.ToString());
            }
            else
            {
                result.Append('-');
                changed = true;
            }
        }

        if (changed)
        {
            // Distinguish names that would otherwise become the same after replacing punctuation or truncating.
            string suffix = "~" + Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(name.ToUpperInvariant())))[..12].ToLowerInvariant();
            int keep = maxLength - suffix.Length;
            if (result.Length > keep)
                result.Length = char.IsHighSurrogate(result[keep - 1]) ? keep - 1 : keep;
            result.Append(suffix);
        }

        return result.ToString();
    }

    private static void Append(Record record)
    {
        lock (Disk)
        {
            var today = DateOnly.FromDateTime(DateTime.Today);
            var day = DateOnly.FromDateTime(record.Time.DateTime);
            if (day < today.AddDays(-6) || day > today) return;

            try
            {
                AppendToRoot(ResolveRoot());
            }
            catch (UnauthorizedAccessException)
            {
                // A date directory or file can become unwritable after the root was selected.
                try
                {
                    _prunedOn = null;
                    AppendToRoot(_root = FallbackRoot());
                }
                catch (Exception ex) when (IsFileError(ex)) { }
            }
            catch (Exception ex) when (IsFileError(ex)) { }

            void AppendToRoot(string root)
            {
                PruneOnce(root, today);
                var directory = PrepareDay(root, day);
                var message = record.Message;
                if (message.AsSpan().IndexOfAny('\r', '\n') >= 0)
                    message = message.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", Environment.NewLine + RecordIndent);
                var entry = Utf8.GetBytes(record.Time.ToString(TimestampFormat, CultureInfo.InvariantCulture)
                    + ProcessHeader(record.ProcessId) + message + Environment.NewLine);

                // The date marker also serializes rotation and append across processes and Windows sessions.
                using (LockDay(directory))
                {
                    var category = PrepareCategory(directory, CategoryFor(record.Component));
                    var path = Path.Combine(category, FilePrefix + record.Component
                        + (record.Session is null ? "" : "." + record.Session) + ".log");
                    RejectReparsePoint(path);
                    if (File.Exists(path) && new FileInfo(path).Length + entry.Length > MaxBytes)
                    {
                        RejectReparsePoint(path + ".old");
                        File.Move(path, path + ".old", overwrite: true);
                    }
                    using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete);
                    file.Write(entry);
                }

                if (_processRole == "agent" && !string.Equals(root, _preferredRoot, StringComparison.OrdinalIgnoreCase))
                    AgentLineWrittenOutsideHost?.Invoke(new(record.Time, record.Component, record.Message, record.Session, root));
            }
        }
    }

    private static string ResolveRoot()
    {
        if (_root is not null) return _root;
        string primary = Path.Combine(_programDirectory, "LOG");
        if (_preferredRoot is { } preferred && TryOpenRoot(preferred)) return _root = preferred;
        return _root = TryOpenRoot(primary) ? primary : FallbackRoot();
    }

    private static bool TryOpenRoot(string root)
    {
        try
        {
            RejectReparsePoint(root);
            Directory.CreateDirectory(root);
            string probe = Path.Combine(root, ".write-" + Guid.NewGuid().ToString("N"));
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (Exception ex) when (IsFileError(ex)) { return false; }
    }

    private static string FallbackRoot()
    {
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_programDirectory));
        string identity = Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(directory.ToUpperInvariant())))[..16];
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SoulLink", "LOG", identity);
    }

    private static string PrepareDay(string root, DateOnly day)
    {
        RejectReparsePoint(root);
        string directory = DayDirectory(root, day);
        RejectReparsePoint(directory);
        Directory.CreateDirectory(directory);
        string marker = Path.Combine(directory, Marker);
        RejectReparsePoint(marker);
        if (!File.Exists(marker))
        {
            try { using var file = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite); }
            catch (IOException) when (File.Exists(marker)) { RejectReparsePoint(marker); }
        }
        return directory;
    }

    private static string DayDirectory(string root, DateOnly day) =>
        Path.Combine(root, day.ToString(DayFormat, CultureInfo.InvariantCulture));

    private static FileStream LockDay(string directory)
    {
        string marker = Path.Combine(directory, Marker);
        RejectReparsePoint(marker);
        for (int attempt = 0; ; attempt++)
        {
            try { return new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.None); }
            catch (IOException ex) when (attempt < 6 && (ex.HResult & 0xffff) is 32 or 33)
            {
                Thread.Sleep(1 << attempt);
            }
        }
    }

    private static string PrepareCategory(string directory, (string English, string Chinese) names)
    {
        string path = Path.Combine(directory, UseChinese ? names.Chinese : names.English);
        RejectReparsePoint(path);
        if (Directory.Exists(path)) return path;

        // A language change during the day should not split an existing category into two files.
        string alternate = Path.Combine(directory, UseChinese ? names.English : names.Chinese);
        if (Directory.Exists(alternate) && !IsReparsePoint(alternate)) return alternate;
        Directory.CreateDirectory(path);
        return path;
    }

    private static IEnumerable<string> CategoryDirectories(string directory)
    {
        foreach (var names in Categories)
        {
            string english = Path.Combine(directory, names.English);
            string chinese = Path.Combine(directory, names.Chinese);
            if (Directory.Exists(english) && !IsReparsePoint(english)) yield return english;
            if (Directory.Exists(chinese) && !IsReparsePoint(chinese)) yield return chinese;
        }
    }

    private static IEnumerable<string> LogFiles(string directory)
    {
        foreach (string file in Directory.EnumerateFiles(directory, FilePrefix + "*"))
            if (IsLogFile(file) && !IsReparsePoint(file)) yield return file;
    }

    private static IEnumerable<string> DayLogFiles(string directory)
    {
        foreach (string file in LogFiles(directory)) yield return file;
        foreach (string category in CategoryDirectories(directory))
            foreach (string file in LogFiles(category)) yield return file;
    }

    internal static IEnumerable<AgentLogFile> FindAgentLogs(string root, DateOnly day, int session, uint pid)
    {
        string directory = DayDirectory(root, day);
        if (!Directory.Exists(directory) || IsReparsePoint(root) || IsReparsePoint(directory)) yield break;
        string sessionSuffix = "." + SessionName(session);
        string currentSuffix = sessionSuffix + ".log";
        string legacySuffix = sessionSuffix + "-pid-" + pid.ToString(CultureInfo.InvariantCulture) + ".log";
        foreach (string file in DayLogFiles(directory))
        {
            string archiveName = Path.GetRelativePath(directory, file).Replace('\\', '/');
            string leaf = Path.GetFileName(file);
            if (leaf.EndsWith(".old", StringComparison.Ordinal)) leaf = leaf[..^4];
            if (!WithoutImportPrefix(leaf.AsSpan(FilePrefix.Length)).StartsWith("agent-", StringComparison.Ordinal)) continue;
            if (leaf.EndsWith(legacySuffix, StringComparison.Ordinal)) yield return new(file, archiveName, Grouped: false);
            else if (Path.GetDirectoryName(file) != directory && leaf.EndsWith(currentSuffix, StringComparison.Ordinal))
                yield return new(file, archiveName, Grouped: true);
        }
    }

    internal static bool AcceptAgentLogLine(string line, bool grouped, uint pid, DateTimeOffset processStart, bool previousAccepted)
    {
        if (line.Length >= TimestampLength && DateTimeOffset.TryParseExact(line.AsSpan(0, TimestampLength), TimestampFormat,
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
            return at >= processStart && (!grouped || line.AsSpan(TimestampLength).StartsWith(ProcessHeader(pid), StringComparison.Ordinal));
        return previousAccepted && (!grouped || line.StartsWith(RecordIndent, StringComparison.Ordinal));
    }

    private static ReadOnlySpan<char> WithoutImportPrefix(ReadOnlySpan<char> component)
    {
        if (component.StartsWith("windows-", StringComparison.Ordinal)) return component[8..];
        if (component.StartsWith("installation-", StringComparison.Ordinal)) return component[13..];
        return component;
    }

    private static void PruneOnce(string root, DateOnly today)
    {
        if (_prunedOn == today) return;
        _prunedOn = today;
        Prune(root, today);
    }

    internal static void Prune(string root, DateOnly today)
    {
        try
        {
            RejectReparsePoint(root);
            if (!Directory.Exists(root)) return;
            foreach (string directory in Directory.EnumerateDirectories(root))
            {
                try
                {
                    if (!TryReadDay(directory, out var day) || day >= today.AddDays(-6)) continue;
                    RejectReparsePoint(directory);
                    string marker = Path.Combine(directory, Marker);
                    RejectReparsePoint(marker);
                    if (!File.Exists(marker)) continue;
                    using (LockDay(directory))
                    {
                        foreach (string file in DayLogFiles(directory)) File.Delete(file);
                        foreach (string category in CategoryDirectories(directory))
                        {
                            using var categoryEntries = Directory.EnumerateFileSystemEntries(category).GetEnumerator();
                            if (!categoryEntries.MoveNext()) Directory.Delete(category);
                        }
                    }
                    using var entries = Directory.EnumerateFileSystemEntries(directory).GetEnumerator();
                    int count = 0;
                    while (count < 2 && entries.MoveNext()) count++;
                    if (count != 1) continue;
                    File.Delete(marker);
                    Directory.Delete(directory);
                }
                catch (Exception ex) when (IsFileError(ex)) { }
            }
        }
        catch (Exception ex) when (IsFileError(ex)) { }
    }

    private static void ImportSnapshots(string source, string target, DateOnly today, string prefix, bool engineOnly)
    {
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(source)) return;
        RejectReparsePoint(source);
        foreach (string dir in Directory.EnumerateDirectories(source))
        {
            if (!TryReadDay(dir, out var day) || day < today.AddDays(-6) || day > today || IsReparsePoint(dir)) continue;
            if (!engineOnly && !File.Exists(Path.Combine(dir, Marker))) continue;
            foreach (string path in DayLogFiles(dir))
            {
                try
                {
                    string name = Path.GetFileName(path);
                    if (engineOnly && !name.StartsWith(FilePrefix + "broker-", StringComparison.OrdinalIgnoreCase)
                        && !name.StartsWith(FilePrefix + "agent-", StringComparison.OrdinalIgnoreCase)
                        && !name.StartsWith(FilePrefix + "system-launcher-", StringComparison.OrdinalIgnoreCase)) continue;
                    var input = new FileInfo(path);
                    var stamp = (input.Length, input.LastWriteTimeUtc);
                    if (stamp.Length > MaxBytes) continue;
                    if (Imported.TryGetValue(path, out var last) && (last.Length, last.Modified) == stamp
                        && File.Exists(last.Destination)) continue;
                    string targetDay = PrepareDay(target, day);
                    string destinationName = FilePrefix + prefix + name[FilePrefix.Length..];
                    string destination = Path.Combine(targetDay, destinationName);
                    using (LockDay(targetDay))
                    {
                        if (!File.Exists(destination))
                        {
                            string component = WithoutImportPrefix(name.AsSpan(FilePrefix.Length,
                                name.IndexOf('.', FilePrefix.Length) - FilePrefix.Length)).ToString();
                            destination = Path.Combine(PrepareCategory(targetDay, CategoryFor(component)), destinationName);
                        }
                    }
                    CopySnapshot(path, destination);
                    Imported[path] = (stamp.Length, stamp.LastWriteTimeUtc, destination);
                }
                catch (Exception ex) when (IsFileError(ex)) { }
            }
        }
        foreach (string prior in new List<string>(Imported.Keys))
        {
            string directory = Path.GetDirectoryName(prior)!;
            if ((TryReadDay(directory, out var day) || TryReadDay(Path.GetDirectoryName(directory)!, out day))
                && day < today.AddDays(-6)) Imported.Remove(prior);
        }
    }

    private static void CopySnapshot(string source, string destination)
    {
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            RejectReparsePoint(destination);
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                input.CopyTo(output);
            File.Move(temporary, destination, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static bool TryReadDay(string directory, out DateOnly day) => DateOnly.TryParseExact(
        Path.GetFileName(directory), DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    private static bool IsLogFile(string path) => path.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".log.old", StringComparison.OrdinalIgnoreCase);

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static void RejectReparsePoint(string path)
    {
        if (IsReparsePoint(path)) throw new UnauthorizedAccessException("日志路径不能是重解析点。");
    }

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or System.Security.SecurityException;
}
