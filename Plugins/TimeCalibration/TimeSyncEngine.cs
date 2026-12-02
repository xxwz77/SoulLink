using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Plugins.TimeCalibration;

internal enum TimeSyncSource { AlibabaCloud, NationalTimeServiceCenter, Microsoft }

internal readonly record struct TimeSyncResult(bool Success, string Message, TimeSpan? Offset);

internal static class TimeSyncEngine
{
    private const int RequiredSamples = 3;
    private const int MaximumParallelPeers = 3;
    private const int MinimumQueryBudget = 6;
    private const int MaximumQueryBudget = 9;
    private const int NtpPort = 123;
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan QuerySpacing = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan DnsTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan LocalClockTolerance = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan SampleSpreadLimit = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MinimumCorrection = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan MaximumCorrection = TimeSpan.FromMinutes(5);

    internal static string GetHostName(TimeSyncSource source) => source switch
    {
        TimeSyncSource.AlibabaCloud => "ntp.aliyun.com",
        TimeSyncSource.NationalTimeServiceCenter => "ntp.ntsc.ac.cn",
        TimeSyncSource.Microsoft => "time.windows.com",
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    internal static async Task<TimeSyncResult> SynchronizeAsync(TimeSyncSource source, CancellationToken cancellationToken,
        Func<Func<TimeSyncResult>, TimeSyncResult>? applyGate = null)
    {
        var started = TimeSyncClockReading.Now();
        var (sample, error) = await MeasureAsync(source, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (sample is not { } measurement) return new TimeSyncResult(false, error, null);

        TimeSyncResult Apply() => Complete(measurement, started, TimeSyncClockReading.Now, SetUtc, cancellationToken);
        return applyGate?.Invoke(Apply) ?? Apply();
    }

    internal static async Task<(TimeSyncSample? Sample, string Error)> MeasureAsync(TimeSyncSource source,
        CancellationToken cancellationToken)
    {
        string host = GetHostName(source);
        IPAddress[] addresses;
        using (var dns = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            dns.CancelAfter(DnsTimeout);
            try
            {
                addresses = await Dns.GetHostAddressesAsync(host, dns.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return (null, "解析授时源地址超时");
            }
            catch (SocketException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return (null, "无法解析授时源地址");
            }
        }

        if (addresses.Length == 0) return (null, "授时源没有可用地址");

        var samples = new List<TimeSyncSample>(RequiredSamples);
        var refused = new HashSet<IPAddress>();
        bool answered = false;
        bool receivedInvalidSample = false;
        int parallelPeers = Math.Min(addresses.Length, MaximumParallelPeers);
        int queryBudget = Math.Clamp(addresses.Length * RequiredSamples, MinimumQueryBudget, MaximumQueryBudget);
        for (int index = 0; index < queryBudget && samples.Count < RequiredSamples; index += parallelPeers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (index > 0) await Task.Delay(QuerySpacing, cancellationToken).ConfigureAwait(false);

            // Query distinct addresses in each round so a slow endpoint cannot block the other peers.
            var queries = new List<Task<(IPAddress Address, TimeSyncSample? Sample, bool Answered, bool StopQuerying)>>(parallelPeers);
            for (int peer = index; peer < Math.Min(index + parallelPeers, queryBudget); peer++)
            {
                IPAddress address = addresses[peer % addresses.Length];
                if (!refused.Contains(address)) queries.Add(QueryAsync(address, cancellationToken));
            }
            foreach (var (address, sample, gotResponse, stopQuerying) in
                await Task.WhenAll(queries).ConfigureAwait(false))
            {
                if (sample is { } valid) samples.Add(valid);
                else if (gotResponse && !stopQuerying) receivedInvalidSample = true;
                answered |= gotResponse;
                if (stopQuerying) refused.Add(address);
            }
            if (refused.Count == addresses.Length) break;
        }

        if (samples.Count >= RequiredSamples)
            return SelectMeasurement(samples) is { } measurement
                ? (measurement, "")
                : (null, "授时样本偏差不一致，请稍后重试");
        if (refused.Count == addresses.Length) return (null, "授时源拒绝或限制了请求，请稍后重试");
        if (receivedInvalidSample) return (null, "授时源返回的有效样本不足");
        return answered
            ? (null, "授时源回应不足，请稍后重试")
            : (null, "无法连接授时源，请检查网络和 UDP 123 端口");
    }

    internal static TimeSyncSample? SelectMeasurement(List<TimeSyncSample> samples)
    {
        if (samples.Count < RequiredSamples) return null;
        samples.Sort((left, right) => left.Offset.CompareTo(right.Offset));
        return samples[^1].Offset - samples[0].Offset <= SampleSpreadLimit ? samples[samples.Count / 2] : null;
    }

    private static async Task<(IPAddress Address, TimeSyncSample? Sample, bool Answered, bool StopQuerying)> QueryAsync(
        IPAddress address, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(QueryTimeout);
        try
        {
            using var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            await socket.ConnectAsync(new IPEndPoint(address, NtpPort), timeout.Token).ConfigureAwait(false);
            var request = new byte[TimeSyncNtp.PacketSize];
            var response = new byte[TimeSyncNtp.MaximumPacketSize + 1];
            ulong origin = TimeSyncNtp.WriteRequest(request);
            var sent = TimeSyncClockReading.Now();
            await socket.SendAsync(request, SocketFlags.None, timeout.Token).ConfigureAwait(false);
            int receivedBytes = await socket.ReceiveAsync(response, SocketFlags.None, timeout.Token).ConfigureAwait(false);
            var received = TimeSyncClockReading.Now();
            if (!received.AgreesWith(sent, LocalClockTolerance)) return (address, null, true, false);

            bool valid = TimeSyncNtp.TryReadSample(response.AsSpan(0, receivedBytes), origin, sent.Utc,
                Stopwatch.GetElapsedTime(sent.Timestamp, received.Timestamp), out var sample, out bool stopQuerying);
            return (address, valid ? sample : null, true, stopQuerying);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (address, null, false, false);
        }
        catch (SocketException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return (address, null, false, false);
        }
    }

    internal static TimeSyncResult Complete(TimeSyncSample sample, TimeSyncClockReading started,
        Func<TimeSyncClockReading> readClock, Func<DateTimeOffset, int> setUtc, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TimeSpan offset = sample.Offset;
        if (offset.Duration() > MaximumCorrection)
            return new(false, "系统时间偏差超过 5 分钟，请先手动调整后再校准", offset);

        var now = readClock();
        if (!now.AgreesWith(started, LocalClockTolerance))
            return new(false, "采样期间系统时间已变化，请重新校准", offset);

        if (offset.Duration() <= MinimumCorrection || offset.Duration() <= sample.Uncertainty)
            return new(true, "系统时间已在测量允许误差内", offset);

        DateTimeOffset target = now.Utc + offset;
        cancellationToken.ThrowIfCancellationRequested();
        int error = setUtc(target);
        if (error is 5 or 1314) return new(false, "当前进程没有修改系统时间的权限", offset);
        if (error != 0) return new(false, $"Windows 无法修改系统时间（错误 {error}）", offset);

        var verified = readClock();
        var expected = new TimeSyncClockReading(target, now.Timestamp);
        return verified.AgreesWith(expected, LocalClockTolerance)
            ? new(true, "已校准系统时间", offset)
            : new(false, "Windows 已接受设置，但当前时间未通过复核", offset);
    }

    private static int SetUtc(DateTimeOffset target)
    {
        var utc = target.UtcDateTime;
        var value = new SystemTime
        {
            Year = (ushort)utc.Year, Month = (ushort)utc.Month, Day = (ushort)utc.Day,
            Hour = (ushort)utc.Hour, Minute = (ushort)utc.Minute, Second = (ushort)utc.Second,
            Milliseconds = (ushort)utc.Millisecond
        };
        // SetSystemTime temporarily enables the existing SeSystemtimePrivilege on Windows.
        return SetSystemTime(in value) ? 0 : Marshal.GetLastPInvokeError();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTime
    {
        internal ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetSystemTime(in SystemTime time);
}
