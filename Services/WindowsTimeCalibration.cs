using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace SoulLink.Services;

internal static class WindowsTimeCalibration
{
    private static IDisposable? _tick;
    private static DateOnly? _lastCheckedDay;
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
        if (_lastCheckedDay == day) return;
        string marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "SoulLink", "windows-time-attempts.log");
        try
        {
            RunIfDue(marker, LocalDay, Resync);
            _lastCheckedDay = LocalDay();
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

    internal static bool RunIfDue(string marker, Func<DateOnly> today, Action run)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        using var stream = new FileStream(marker, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var attemptedDays = new HashSet<string>(StringComparer.Ordinal);
        using (var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true))
            while (reader.ReadLine() is { } line) attemptedDays.Add(line);

        bool Mark(DateOnly date)
        {
            string key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (!attemptedDays.Add(key)) return false;
            stream.Seek(0, SeekOrigin.End);
            stream.Write(Encoding.UTF8.GetBytes("\n" + key + "\n"));
            stream.Flush(flushToDisk: true);
            return true;
        }

        if (!Mark(today())) return false;
        try { run(); }
        finally { Mark(today()); }
        return true;
    }

    private static void Resync()
    {
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "w32tm.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("/resync");
            using var process = Process.Start(start) ?? throw new InvalidOperationException();
            if (!process.WaitForExit(20_000))
            {
                try { process.Kill(entireProcessTree: false); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
                LogBus.Warn("系统时间校准超时", "Windows 时间服务未及时应答");
            }
            else if (process.ExitCode == 0)
                LogBus.Info("系统时间已校准", "Windows 时间服务");
            else
                LogBus.Warn("系统时间校准失败", "Windows 时间服务退出代码 " + process.ExitCode);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            LogBus.Warn("无法启动系统时间校准", ex.GetType().Name);
        }
    }
}
