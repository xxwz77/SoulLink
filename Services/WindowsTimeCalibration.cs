using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.ServiceProcess;
using System.Text;

namespace SoulLink.Services;

internal static class WindowsTimeCalibration
{
    private static IDisposable? _tick;
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(15);
    private static readonly Encoding CommandEncoding = CodePagesEncodingProvider.Instance.GetEncoding(0) ?? Encoding.UTF8;
    private static readonly HashSet<string> LocalTimeSources = new(StringComparer.OrdinalIgnoreCase)
    {
        "LOCL", "Local", "Local CMOS Clock", "Local Clock", "Free-running System Clock", "Unspecified",
        "未指定", "本地 CMOS 时钟", "本地 CMOS 時鐘", "本機 CMOS 時鐘", "本机 CMOS 时钟",
        "本地时钟", "本機時鐘", "自由运行的系统时钟", "自由運行的系統時鐘"
    };
    private static DateOnly? _lastSyncedDay;
    private static DateOnly? _lastMarkerError;

    internal static void Start()
        => _tick ??= TickHub.RegisterBackground("WindowsTimeCalibration", 60, Tick);

    internal static void Stop()
    {
        _tick?.Dispose();
        _tick = null;
    }

    private static DateOnly LocalDay() => DateOnly.FromDateTime(DateTime.Now);

    private static void Tick()
    {
        var day = LocalDay();
        if (_lastSyncedDay == day) return;
        string marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "SoulLink", "windows-time-attempts.log");
        try
        {
            _lastSyncedDay = RunIfDue(marker, () => DateTimeOffset.Now, Resync);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
        {
            // Another SoulLink process holds the host-wide marker while synchronizing.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (_lastMarkerError == day) return;
            _lastMarkerError = day;
            LogBus.Warn("未能记录系统时间校准", ex.GetType().Name);
        }
    }

    internal static DateOnly? RunIfDue(string marker, Func<DateTimeOffset> now, Func<bool> resync)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        using var stream = new FileStream(marker, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        DateOnly? lastSync = null;
        DateTimeOffset? lastAttempt = null;
        using (var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true))
            while (reader.ReadLine() is { } line)
            {
                // Bare dates from older releases only record that a command was attempted.
                if (line.StartsWith("synced ", StringComparison.Ordinal) &&
                    DateOnly.TryParseExact(line.AsSpan(7), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var day))
                {
                    lastSync = day;
                    lastAttempt = null;
                }
                else if (line.StartsWith("attempt ", StringComparison.Ordinal) &&
                    DateTimeOffset.TryParseExact(line.AsSpan(8), "O", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var at))
                    lastAttempt = at;
            }

        var started = now();
        if (lastSync == DateOnly.FromDateTime(started.DateTime)) return lastSync;
        if (lastAttempt is { } attempt && started >= attempt && started - attempt < RetryInterval) return null;

        // Persist the retry interval before issuing the command in case the app is closed mid-sync.
        AppendMarker(stream, "attempt " + started.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        if (!resync()) return null;

        var syncedDay = DateOnly.FromDateTime(now().DateTime);
        AppendMarker(stream, "synced " + syncedDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return syncedDay;
    }

    private static void AppendMarker(FileStream stream, string line)
    {
        stream.Seek(0, SeekOrigin.End);
        stream.Write(Encoding.UTF8.GetBytes("\n" + line + "\n"));
        stream.Flush(flushToDisk: true);
    }

    private static bool Resync()
    {
        try
        {
            using var service = new ServiceController("W32Time");
            var status = service.Status;
            if (status == ServiceControllerStatus.Stopped)
            {
                if (service.StartType == ServiceStartMode.Disabled)
                {
                    LogBus.Warn("系统时间校准失败", "Windows 时间服务已禁用");
                    return false;
                }
                try { service.Start(); }
                catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 1056 })
                {
                    // Windows may start this trigger-start service as we reach it.
                }
            }
            else if (status is not (ServiceControllerStatus.Running or ServiceControllerStatus.StartPending))
            {
                LogBus.Warn("系统时间校准失败", "Windows 时间服务状态 " + status);
                return false;
            }
            if (status != ServiceControllerStatus.Running)
                service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));

            long syncStart = Stopwatch.GetTimestamp();
            var resync = RunTimeCommand("/resync");
            if (resync.ExitCode == null)
            {
                LogBus.Warn("系统时间校准超时", "Windows 时间服务未及时应答");
                return false;
            }
            if (resync.ExitCode != 0)
            {
                LogBus.Warn("系统时间校准失败", "Windows 时间服务退出代码 " + resync.ExitCode);
                return false;
            }
            var verification = QueryStatus();
            if (verification.ExitCode != 0 || !IsSynchronized(verification.Output, DateTime.Now,
                Stopwatch.GetElapsedTime(syncStart)))
            {
                LogBus.Warn("系统时间校准尚未确认", "Windows 时间服务未报告已同步的时间源，稍后重试");
                return false;
            }
            LogBus.Info("系统时间已校准", "Windows 时间服务");
            return true;
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            LogBus.Warn("系统时间校准超时", "Windows 时间服务未及时启动");
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            var error = ex as Win32Exception ?? ex.InnerException as Win32Exception;
            LogBus.Warn("无法启动系统时间校准", error == null ? ex.GetType().Name : "Windows 错误 " + error.NativeErrorCode);
            return false;
        }
    }

    internal static (int? ExitCode, string Output) QueryStatus() => RunTimeCommand("/query", "/status");

    private static (int? ExitCode, string Output) RunTimeCommand(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "w32tm.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = CommandEncoding,
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        var output = process.StandardOutput.ReadToEndAsync();
        if (process.WaitForExit(20_000)) return (process.ExitCode, output.GetAwaiter().GetResult());

        // Only terminate the child created with our own identity and process handle.
        try { process.Kill(entireProcessTree: false); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        return (null, "");
    }

    private enum StatusField { Leap, Stratum, ReferenceId, Source, LastSync }

    internal static bool IsSynchronized(string output, DateTime verifiedAt, TimeSpan elapsed)
    {
        var values = new Dictionary<StatusField, string>();
        using var reader = new StringReader(output);
        while (reader.ReadLine() is string line)
        {
            int separator = line.IndexOfAny([':', '：']);
            if (separator < 0) continue;
            StatusField? field = line[..separator].Trim().ToUpperInvariant() switch
            {
                "LEAP INDICATOR" or "LEAP 指示符" or "LEAP 指示器" or "闰秒指示器" or "閏秒指示器" => StatusField.Leap,
                "STRATUM" or "层次" or "层级" or "階層" or "層級" or "層次" => StatusField.Stratum,
                "REFERENCEID" or "REFERENCE ID" or "引用 ID" or "参考 ID" or "參考 ID" => StatusField.ReferenceId,
                "SOURCE" or "源" or "来源" or "來源" => StatusField.Source,
                "LAST SUCCESSFUL SYNC TIME" or "上次成功同步时间" or "上次成功同步時間" => StatusField.LastSync,
                _ => null
            };
            if (field is { } key && !values.TryAdd(key, line[(separator + 1)..].Trim())) return false;
        }

        if (!values.TryGetValue(StatusField.Leap, out string? leap) || !TryReadStatusNumber(leap, out int leapValue) || leapValue > 2 ||
            !values.TryGetValue(StatusField.Stratum, out string? stratum) || !TryReadStatusNumber(stratum, out int level) || level is < 1 or > 15 ||
            !values.TryGetValue(StatusField.ReferenceId, out string? referenceId) ||
            !values.TryGetValue(StatusField.Source, out string? source) || source.Length == 0 || source.Contains('\uFFFD') ||
            LocalTimeSources.Contains(source) || !values.TryGetValue(StatusField.LastSync, out string? lastSync) ||
            !IsRecentSample(lastSync, verifiedAt, elapsed))
            return false;

        ReadOnlySpan<char> reference = LeadingStatusValue(referenceId);
        return reference.Length == 10 && reference.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(reference[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint code) &&
            code is not (0x4C4F434C or 0x4C434F4C); // LOCL in either byte order.
    }

    private static bool IsRecentSample(string text, DateTime verifiedAt, TimeSpan elapsed)
    {
        // w32tm prints local wall time rounded to seconds. The wall clock itself can move during /resync.
        if (!DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out var sample) &&
            !DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out sample))
            return false;
        var age = verifiedAt - sample;
        return age >= TimeSpan.Zero && age <= elapsed + TimeSpan.FromSeconds(1);
    }

    private static bool TryReadStatusNumber(string value, out int number)
        => int.TryParse(LeadingStatusValue(value), NumberStyles.None, CultureInfo.InvariantCulture, out number);

    private static ReadOnlySpan<char> LeadingStatusValue(string value)
    {
        var text = value.AsSpan();
        int end = text.IndexOfAny([' ', '\t', '(', '（']);
        return end < 0 ? text : text[..end];
    }
}
