using System;
using SoulLink.Services;
using Notice = SoulLink.Services.NativeCpuTransportHealth.Notice;

internal static class NativeCpuTransportHealthCheck
{
    internal static void Run()
    {
        static NativeCpuTransportHealth Start() => new(0, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(5));
        static void Require(bool valid, string test)
        {
            if (!valid) throw new InvalidOperationException(test);
        }

        var live = Start();
        live.SetDrawing(true);
        live.Posted(1, 1);
        live.Painted(2, 1);
        for (int i = 1; i <= 120; ++i)
        {
            // No PDU, no change in desktop, and then explicitly no local consumer.
            if (i == 61) { live.SetDrawing(false); live.Posted(60_500, 2); }
            live.Poll(i * 1000, 0, 1);
            Require(live.Check(i * 1000, false) == (i % 60 == 0 ? Notice.Sample : Notice.None),
                "Static/hidden desktop must not fail a live transport");
        }
        var blocked = Start();
        blocked.SetDrawing(true);
        for (int i = 1; i <= 10; ++i)
        {
            blocked.Poll(i * 1000, i, i);
            blocked.Posted(i * 1000, i);
            Require(blocked.Check(i * 1000, false) == (i == 6 ? Notice.PaintDelayed : Notice.None),
                "A blocked WPF consumer is diagnosed once without disconnecting");
        }
        blocked.Painted(10_300, 10);
        Require(blocked.Check(11_000, false) == Notice.PaintResumed, "A completed commit ends the warning");
        string summary = blocked.Describe(11_000);
        Require(summary.Contains("decode_age_ms=1000") && summary.Contains("paint_age_ms=700") &&
            summary.Contains("submitted=10 painted=10"), "Separate stages use the same monotonic timebase");
        Require(blocked.Check(14_400_000, false) == Notice.Sample, "Do not treat OS suspension as stalled polling");
        for (int i = 1; i <= 15; ++i)
            Require(blocked.Check(14_400_000 + i * 1000, false) == (i == 15 ? Notice.PollStalled : Notice.None),
                "Repeated missed polls after the resume grace period are detected");
        var wts = Start();
        Require(wts.Check(1000, true) == Notice.None && wts.Check(2000, false) == Notice.None &&
            wts.Check(3000, true) == Notice.None && wts.Check(60_000, true) == Notice.Sample &&
            wts.Check(61_000, true) == Notice.SessionDisconnected, "Require consecutive verified WTS samples");
        var legacy = new NativeCpuTransportHealth(0, default, default);
        for (int i = 1; i <= 30; ++i)
            Require(legacy.Check(i * 1000, false) == Notice.None, "Old module cannot opt into a poll timeout implicitly");
        Console.WriteLine("PASS CPU transport health, WPF lag, idle desktop, wake grace, WTS and legacy policy");
    }
}
