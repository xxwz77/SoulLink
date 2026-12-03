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
    private const string FilePrefix = "SoulLink.";
    private const string Marker = ".soullink-log-directory";
    private const long MaxBytes = 5L * 1024 * 1024;
    private const int MaxLineLength = 32 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private static readonly object Disk = new();
    private static readonly BlockingCollection<Record> Queue = new(1024);
    private static readonly Lazy<Task> Worker = new(StartWorker);
    private static readonly Dictionary<string, (long Length, DateTime Modified)> Imported = new(StringComparer.OrdinalIgnoreCase);
    private static string _programDirectory = Path.GetDirectoryName(Environment.ProcessPath) is { } exeDir
        && !string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase)
        ? exeDir : AppContext.BaseDirectory;
    private static string? _preferredRoot;
    private static string? _processRole;
    private static string? _processSession;
    private static string? _root;
    private static DateOnly? _prunedOn;
    private static int _flushed;

    private sealed record Record(DateTimeOffset Time, string Component, string Message, string? Session);
    internal sealed record AgentLine(DateTimeOffset Time, string Component, string Message, string? Session, string Root);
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
            _processSession = $"session-{process.SessionId}-pid-{Environment.ProcessId}";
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
    {
        try
        {
            _ = Worker.Value;
            Queue.TryAdd(CreateRecord(time, component, message, session));
        }
        catch (InvalidOperationException) { }
    }

    internal static void WriteCritical(string component, string message, string? session = null)
        => Append(CreateRecord(DateTimeOffset.Now, component, message, session));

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
            foreach (var record in Queue.GetConsumingEnumerable()) Append(record);
        });
    }

    private static Record CreateRecord(DateTimeOffset time, string component, string message, string? session)
    {
        message ??= "";
        if (message.Length > MaxLineLength) message = message[..MaxLineLength] + " [已截断]";
        var fileComponent = _processRole is { } role ? role + "-" + SafeName(component) : SafeName(component);
        return new(time.ToLocalTime(), fileComponent, message, session is null ? _processSession : SafeName(session));
    }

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
                var path = Path.Combine(directory, FilePrefix + record.Component
                    + (record.Session is null ? "" : "." + record.Session) + ".log");
                var entry = Utf8.GetBytes(record.Time.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)
                    + " " + record.Message + Environment.NewLine);

                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        RejectReparsePoint(path);
                        if (File.Exists(path) && new FileInfo(path).Length + entry.Length > MaxBytes)
                        {
                            RejectReparsePoint(path + ".old");
                            File.Move(path, path + ".old", overwrite: true);
                        }
                        using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                        file.Write(entry);
                        if (_processRole == "agent" && !string.Equals(root, _preferredRoot, StringComparison.OrdinalIgnoreCase))
                            AgentLineWrittenOutsideHost?.Invoke(new(record.Time, record.Component, record.Message, record.Session, root));
                        return;
                    }
                    catch (IOException ex) when (attempt < 2 && (ex.HResult & 0xffff) is 32 or 33)
                    {
                        Thread.Sleep(10);
                    }
                }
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
        string directory = Path.Combine(root, day.ToString(DayFormat, CultureInfo.InvariantCulture));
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
                    foreach (string file in Directory.EnumerateFiles(directory, FilePrefix + "*"))
                    {
                        if (IsLogFile(file) && !IsReparsePoint(file)) File.Delete(file);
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
            foreach (string path in Directory.EnumerateFiles(dir, FilePrefix + "*"))
            {
                try
                {
                    string name = Path.GetFileName(path);
                    if (!IsLogFile(path) || IsReparsePoint(path)) continue;
                    if (engineOnly && !name.StartsWith(FilePrefix + "broker-", StringComparison.OrdinalIgnoreCase)
                        && !name.StartsWith(FilePrefix + "agent-", StringComparison.OrdinalIgnoreCase)
                        && !name.StartsWith(FilePrefix + "system-launcher-", StringComparison.OrdinalIgnoreCase)) continue;
                    var input = new FileInfo(path);
                    var stamp = (input.Length, input.LastWriteTimeUtc);
                    if (stamp.Length > MaxBytes) continue;
                    string destination = Path.Combine(target, Path.GetFileName(dir), FilePrefix + prefix + name[FilePrefix.Length..]);
                    if (Imported.TryGetValue(path, out var last) && last == stamp && File.Exists(destination)) continue;
                    PrepareDay(target, day);
                    CopySnapshot(path, destination);
                    Imported[path] = stamp;
                }
                catch (Exception ex) when (IsFileError(ex)) { }
            }
        }
        foreach (string prior in new List<string>(Imported.Keys))
            if (TryReadDay(Path.GetDirectoryName(prior)!, out var day) && day < today.AddDays(-6)) Imported.Remove(prior);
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
