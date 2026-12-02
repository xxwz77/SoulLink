using SoulLink.Services;

namespace SoulLink.MoraVerify;

internal static class TimeCalibrationCheck
{
    internal static async Task<int> RunAsync(bool queryLiveStatus)
    {
        string root = Directory.CreateTempSubdirectory("soullink-time-check-").FullName;
        var originalStore = MiyousheStore.Shared;
        var db = new MiyousheStore(() => Path.Combine(root, "miyoushe.db"));
        try
        {
            CheckStatusText();
            if (queryLiveStatus) CheckLiveStatus();
            CheckWindowsTimeMarkers(root);
            MiyousheStore.Shared = db;
            await CheckLedgerTimingAsync(db);
            Console.WriteLine("PASS 中英文校时状态、成功标记、失败重试、跨日校时、文件互斥及摩拉拉取时钟回拨");
            return 0;
        }
        finally
        {
            db.CloseForTest();
            MiyousheStore.Shared = originalStore;
            MiyousheHost.ResetTestState();
            Directory.Delete(root, recursive: true);
        }
    }

    private static void CheckStatusText()
    {
        const string english = """
            Leap Indicator: 0(no warning)
            Stratum: 3 (secondary reference - syncd by (S)NTP)
            Precision: -23 (119.209ns per tick)
            Root Delay: 0.0239102s
            Root Dispersion: 0.0410243s
            ReferenceId: 0xC0000201 (source IP: 192.0.2.1)
            Last Successful Sync Time: 12/1/2026 9:30:39 AM
            Source: ntp.example.test
            Poll Interval: 10 (1024s)
            """;
        const string chinese = """
            Leap 指示符: 0(无警告)
            层次: 3 (次要引用)
            引用 ID: 0xC0000201 (源 IP: 192.0.2.1)
            上次成功同步时间: 2026/12/1 9:30:39
            源: ntp.example.test
            """;
        const string local = """
            Leap 指示符: 3(未同步)
            层次: 0 (未指定)
            精度: -23 (每刻度 119.209ns)
            根延迟: 0.0000000s
            根分散: 0.0000000s
            引用 ID: 0x00000000 (未指定)
            上次成功同步时间: 未指定
            源: Local CMOS Clock
            轮询间隔: 10 (1024s)
            """;
        var verifiedAt = new DateTime(2026, 12, 1, 9, 30, 41);
        bool Synced(string text) => WindowsTimeCalibration.IsSynchronized(text, verifiedAt, TimeSpan.FromSeconds(3));
        Expect(Synced(english) && Synced(chinese),
            "可识别英文及中文已同步状态");
        Expect(!Synced(local), "本机未同步的真实 W32Time 输出不能记成功");
        Expect(!Synced(english.Replace("9:30:39", "8:30:39")) && !Synced(chinese.Replace("9:30:39", "10:30:39")) &&
            !Synced(english.Replace("Last Successful Sync Time", "Missing")), "过期、未来及缺失的成功时间不能代表本轮校时");
        Expect(!Synced(english.Replace("0(no warning)", "3(not synchronized)")),
            "闰秒标志明确未同步时不能记成功");
        Expect(!Synced(english.Replace("Stratum: 3", "Stratum: 16")),
            "时钟层级不在 1 到 15 时不能记成功");
        Expect(!Synced(english.Replace("ntp.example.test", "Local CMOS Clock")) &&
            !Synced(chinese.Replace("ntp.example.test", "本地 CMOS 时钟")),
            "即使其他状态正常，也不能把本地时钟当作校准来源");
        Expect(!Synced(english.Replace("0xC0000201", "0x4C4F434C")),
            "LOCL 引用 ID 表示本地来源");
        Expect(Synced(english.Replace("ntp.example.test", "VM IC Time Synchronization Provider")
                .Replace("0xC0000201", "0x00000000").Replace("Stratum: 3", "Stratum: 1")),
            "已同步的虚拟机时间提供程序允许引用 ID 未指定");
        Expect(!Synced("Stratum: 3\nSource: ntp.example.test") &&
            !Synced(english + "\nStratum: 1"),
            "不完整或自相矛盾的结果不能记成功");
    }

    private static void CheckLiveStatus()
    {
        var status = WindowsTimeCalibration.QueryStatus();
        Expect(status.ExitCode == 0 && status.Output.Length > 0, "系统时间只读状态查询失败");
        bool synced = WindowsTimeCalibration.IsSynchronized(status.Output, DateTime.Now, TimeSpan.FromMinutes(1));
        if (status.Output.Contains("Local CMOS Clock", StringComparison.OrdinalIgnoreCase))
        {
            Expect(!synced, "真实 Local CMOS Clock 输出不能记成功");
            Console.WriteLine("PASS 实机只读状态源为 Local CMOS Clock，未确认同步");
        }
        else
        {
            Console.WriteLine($"PASS 实机只读状态查询，已确认同步={synced}");
        }
    }

    private static void CheckWindowsTimeMarkers(string root)
    {
        string marker = Path.Combine(root, "windows-time-attempts.log");
        var now = new DateTimeOffset(2026, 12, 1, 23, 40, 0, TimeSpan.FromHours(8));
        File.WriteAllText(marker, "2026-12-01\n");
        int calls = 0;

        Expect(WindowsTimeCalibration.RunIfDue(marker, () => now, () =>
        {
            calls++;
            return false;
        }) == null && calls == 1, "旧版的日期标记不能替代成功状态");

        now = now.AddMinutes(14);
        Expect(WindowsTimeCalibration.RunIfDue(marker, () => now, UnexpectedRun) == null,
            "失败冷却应通过共享标记保留");
        now = now.AddMinutes(1);
        Expect(WindowsTimeCalibration.RunIfDue(marker, () => now, () =>
        {
            try
            {
                WindowsTimeCalibration.RunIfDue(marker, () => now, UnexpectedRun);
                throw new InvalidOperationException("另一实例在校时期间打开了标记");
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { }
            now = now.AddMinutes(35);
            return true;
        }) == new DateOnly(2026, 12, 2), "15 分钟后重试，按校时后的当地日期记录成功");

        Expect(WindowsTimeCalibration.RunIfDue(marker, () => now, UnexpectedRun) == new DateOnly(2026, 12, 2),
            "重开或另一实例应识别成功日期");
        now = now.AddDays(-1);
        Expect(WindowsTimeCalibration.RunIfDue(marker, () => now, () => false) == null,
            "校时前的日期不应被误写为成功");
        now = now.AddMinutes(-20);
        Expect(WindowsTimeCalibration.RunIfDue(marker, () => now, () => true) == new DateOnly(2026, 12, 1),
            "时钟回拨后，落在未来的失败尝试不能阻止校时");
    }

    private static async Task CheckLedgerTimingAsync(MiyousheStore db)
    {
        const string account = "time-account";
        const string role = "time-role";
        long wallNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long future = wallNow + 24 * 60 * 60_000;
        long recent = wallNow - 5 * 60_000;
        await db.SavePullStatusAsync(new MiyoushePullStatus("before-correction", account, role, "failed", "", 0, 0, future, future));
        Expect(await MiyousheHost.LastLedgerAttemptTickAsync(account, role, default) == null,
            "重开时忽略未来的上次拉取记录");

        await db.SavePullStatusAsync(new MiyoushePullStatus("after-correction", account, role, "inserted", "", 1, 2, recent, recent));
        await db.SavePullStatusAsync(new MiyoushePullStatus("before-correction", account, role, "failed", "", 0, 0, future, future));
        MiyousheHost.ResetTestState();
        Expect(await db.LatestPullStartAsync(account, role, default) == recent,
            "状态更新后仍按首次记录顺序取最近拉取");
        long? restored = await MiyousheHost.LastLedgerAttemptTickAsync(account, role, default);
        Expect(Environment.TickCount64 - restored is >= 5 * 60_000 - 100 and < 6 * 60_000,
            "恢复最近一次有效拉取的单调节流基准");

        long tick = Environment.TickCount64;
        MiyousheHost.NoteLedgerAttempt(account, role, tick);
        MiyousheHost.NoteLedgerAttempt(account, role, tick - 100);
        Expect(await MiyousheHost.LastLedgerAttemptTickAsync(account, role, default) == tick,
            "较早启动的后台检查不会覆盖实际流水拉取时间");
    }

    private static bool UnexpectedRun() => throw new InvalidOperationException("本次不应执行校时");

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
