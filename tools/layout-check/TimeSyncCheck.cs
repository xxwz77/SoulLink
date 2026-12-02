using System.Buffers.Binary;
using System.Diagnostics;
using SoulLink.Plugins.TimeCalibration;

internal static class TimeSyncCheck
{
    private static readonly DateTimeOffset LocalUtc = new(2026, 12, 2, 6, 0, 0, TimeSpan.Zero);
    private static readonly long Monotonic = Stopwatch.GetTimestamp();
    private static readonly TimeSyncClockReading Started = new(LocalUtc, Monotonic);
    private static readonly TimeSpan ExchangeDuration = TimeSpan.FromMilliseconds(46);

    public static async Task Main(string[] args)
    {
        CheckResponses();
        CheckCorrection();
        Console.WriteLine("PASS NTP 响应校验、时钟方向、跨纪元、防误调、取消、权限失败和校时后复核");
        if (args.Contains("--live"))
        {
            await Task.WhenAll(Enum.GetValues<TimeSyncSource>().Select(async source =>
            {
                var (sample, error) = await TimeSyncEngine.MeasureAsync(source, CancellationToken.None);
                Console.WriteLine(sample is { } valid
                    ? $"READ ONLY {TimeSyncEngine.GetHostName(source)} {valid.Offset.TotalMilliseconds:+0.0;-0.0;0} ms"
                    : $"READ ONLY {TimeSyncEngine.GetHostName(source)} {error}");
            }));
        }
    }

    private static void CheckResponses()
    {
        Span<byte> request = stackalloc byte[TimeSyncNtp.PacketSize];
        ulong origin = TimeSyncNtp.WriteRequest(request);
        Expect(request[0] == 0x23 && origin != 0 &&
            BinaryPrimitives.ReadUInt64BigEndian(request[40..]) == origin, "标准客户端请求和发出标识");
        byte[] packet = Reply(origin, LocalUtc, TimeSpan.FromSeconds(-2));

        bool Read(byte[] response, out TimeSyncSample sample, out bool stop)
            => TimeSyncNtp.TryReadSample(response, origin, LocalUtc, ExchangeDuration, out sample, out stop);

        Expect(Read(packet, out var parsed, out _) && parsed.Offset == TimeSpan.FromSeconds(-2),
            "本机时间偏快，计算值为负");
        Expect(Read(Reply(origin, LocalUtc, TimeSpan.FromSeconds(2)), out parsed, out _) &&
            parsed.Offset == TimeSpan.FromSeconds(2), "本机时间偏慢，计算值为正");
        Expect(!Read(packet[..47], out _, out _) && !Read([.. packet, 0], out _, out _), "数据报长度检查");

        Reject(p => p[0] = 0xE4, "闰秒告警");
        Reject(p => p[0] = 0x23, "错误模式");
        Reject(p => p[0] = 0x2C, "错误版本");
        Reject(p => p[1] = 16, "无效时钟层级");
        Reject(p => "LOCL"u8.CopyTo(p.AsSpan(12)), "本地引用");
        Reject(p => p[27] ^= 1, "错误的请求标识");
        Reject(p => p.AsSpan(32, 8).Clear(), "缺少授时接收时间");
        Reject(p => p.AsSpan(16, 8).Clear(), "缺少引用时间");
        Reject(p => WriteStamp(p, 16, LocalUtc.AddDays(-2)), "参考时钟过旧");
        Reject(p => WriteStamp(p, 32, LocalUtc.AddSeconds(-1)), "服务端处理时间为负");
        Reject(p => WriteStamp(p, 40, LocalUtc.AddSeconds(-1)), "服务端处理用时超过往返时间");
        Reject(p => p[9] = 1, "根分散过大");
        Expect(!TimeSyncNtp.TryReadSample(packet, origin, LocalUtc, TimeSpan.FromSeconds(1), out _, out _),
            "网络延迟过大");

        byte[] rateLimit = (byte[])packet.Clone();
        rateLimit[1] = 0;
        "RATE"u8.CopyTo(rateLimit.AsSpan(12));
        Expect(!Read(rateLimit, out _, out bool stop) && stop, "尊重授时源限流");
        rateLimit[24] ^= 1;
        Expect(!Read(rateLimit, out _, out stop) && !stop, "忽略来历不明的限流包");

        var rollover = new DateTimeOffset(2036, 2, 7, 6, 28, 15, TimeSpan.Zero);
        var futurePacket = Reply(origin, rollover, TimeSpan.FromSeconds(2));
        Expect(TimeSyncNtp.TryReadSample(futurePacket, origin, rollover, ExchangeDuration, out var future, out _) &&
            future.Offset == TimeSpan.FromSeconds(2), "2036 年跨 NTP 纪元按有符号差值计算");

        void Reject(Action<byte[]> mutate, string reason)
        {
            byte[] invalid = (byte[])packet.Clone();
            mutate(invalid);
            Expect(!Read(invalid, out _, out _), reason);
        }
    }

    private static byte[] Reply(ulong origin, DateTimeOffset sent, TimeSpan offset)
    {
        var packet = new byte[TimeSyncNtp.PacketSize];
        packet[0] = 0x24; // Version 4, server mode.
        packet[1] = 2;
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(24), origin);
        WriteStamp(packet, 16, sent.AddSeconds(-10) + offset);
        WriteStamp(packet, 32, sent.AddMilliseconds(20) + offset);
        WriteStamp(packet, 40, sent.AddMilliseconds(26) + offset);
        return packet;
    }

    private static void WriteStamp(byte[] packet, int index, DateTimeOffset value)
        => BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(index), TimeSyncNtp.EncodeTimestamp(value));

    private static void CheckCorrection()
    {
        TimeSpan twoSeconds = TimeSpan.FromSeconds(2);
        TimeSyncSample Sample(double milliseconds) => new(TimeSpan.FromMilliseconds(milliseconds), TimeSpan.FromMilliseconds(45));
        Expect(TimeSyncEngine.SelectMeasurement([Sample(-2050), Sample(-2000), Sample(-1960)])?.Offset == -twoSeconds,
            "三次一致结果取中位数");
        Expect(TimeSyncEngine.SelectMeasurement([Sample(-2000), Sample(-1970)]) == null &&
            TimeSyncEngine.SelectMeasurement([Sample(-2010), Sample(-1970), Sample(2000)]) == null,
            "样本数不足或分歧过大不校准");

        foreach (TimeSpan offset in new[] { -twoSeconds, twoSeconds })
        {
            DateTimeOffset simulated = LocalUtc;
            int applied = 0;
            var result = TimeSyncEngine.Complete(new(offset, TimeSpan.Zero), Started,
                () => new(simulated, Monotonic), utc =>
                {
                    applied++;
                    Expect(utc == LocalUtc + offset && utc.Offset == TimeSpan.Zero, "改写目标 UTC 和方向");
                    simulated = utc;
                    return 0;
                }, CancellationToken.None);
            Expect(result.Success && result.Offset == offset && applied == 1, "校时后确认时钟");
        }

        Expect(Complete(Sample(50)).Success, "允许误差内无需写入");
        Expect(Complete(new(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(250))).Success,
            "测量不确定度覆盖偏差时无需写入");
        Expect(!Complete(Sample(301000)).Success && !Complete(Sample(-301000)).Success,
            "限制自动调整的最大幅度");
        Expect(!Complete(Sample(2000), LocalUtc.AddSeconds(-2)).Success &&
            !Complete(Sample(2000), LocalUtc.AddSeconds(2)).Success, "采样期间出现时钟跳变时放弃旧结果");
        Expect(!TimeSyncEngine.Complete(Sample(2000), Started, () => Started, _ => 1314, CancellationToken.None).Success,
            "权限错误不记成成功");
        Expect(!TimeSyncEngine.Complete(Sample(2000), Started, () => Started, _ => 0, CancellationToken.None).Success,
            "Windows 报告成功但时钟未改变时复核失败");

        using var canceled = new CancellationTokenSource();
        try
        {
            TimeSyncEngine.Complete(Sample(2000), Started, () =>
            {
                canceled.Cancel();
                return Started;
            }, UnexpectedWrite, canceled.Token);
            throw new InvalidOperationException("取消后依然完成了校准");
        }
        catch (OperationCanceledException) { }

        TimeSyncResult Complete(TimeSyncSample sample, DateTimeOffset? utc = null)
            => TimeSyncEngine.Complete(sample, Started, () => new(utc ?? LocalUtc, Monotonic), UnexpectedWrite,
                CancellationToken.None);
    }

    private static int UnexpectedWrite(DateTimeOffset _) => throw new InvalidOperationException("本次不应修改时间");

    private static void Expect(bool correct, string reason)
    {
        if (!correct) throw new InvalidOperationException(reason);
    }
}
