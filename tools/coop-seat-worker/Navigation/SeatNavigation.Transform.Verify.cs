namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private static void VerifyTransform()
    {
        var origin = new WorldPoint(13979.16, 470.81);
        var path = new WorldPoint(13980.28, 468.64);
        var far = new WorldPoint(13982.29, 463.10);
        if (!TransformOrigin(origin, null, origin) || !TransformOrigin(origin, path, path) ||
            TransformOrigin(origin, null, path) || TransformOrigin(origin, path, far) ||
            TransformOrigin(origin, far, far))
            throw new InvalidDataException("前一段松键后的稳定点判断错误。");

        // No button, target position or template input is needed at any stage.
        var stop = new TransformProgress(0);
        if (stop.Observe(origin, 100, 110) || stop.Observe(origin, 400, 410) ||
            stop.Observe(null, 500, 510) || stop.Observe(path, 600, 610) ||
            stop.Observe(path, 950, 960) || !stop.Observe(path, 1250, 1260))
            throw new InvalidDataException("附身前停稳后才可记录基准。");

        var still = new TransformProgress(1000, origin);
        for (int at = 1100; at < 10000; at += 100)
        {
            var noisy = origin with { X = origin.X + (at % 200 == 0 ? .95 : -.95) };
            if (still.Observe(at == 2600 ? far : noisy, at, at + 10) || still.Moved)
                throw new InvalidDataException("静止抖动或孤立误定位被算作附身位移。");
        }
        if (still.Failure(10000) != "transform-unconfirmed")
            throw new InvalidDataException("未识别附身后无位移。");

        var late = new TransformProgress(1000, origin);
        if (late.Observe(far, 990, 1020) || late.Observe(far, 1200, 1500) ||
            late.Observe(far, 1600, 1610) || late.Observe(far, 1600, 1620) || late.Moved ||
            late.Observe(origin, 9500, 9510) || late.Observe(path, 9700, 9710) ||
            late.Observe(path, 9900, 9910) || !late.Moved || late.Deadline != 14410)
            throw new InvalidDataException("过期帧、重复帧或延迟位移复核错误。");
        // Displacement can begin at the very end of the first window. Sliding
        // by small increments must reset the independent landing hold.
        for (int i = 1; i <= 8; ++i)
            if (late.Observe(path with { X = path.X + i * .65 }, 9900 + i * 150, 9910 + i * 150))
                throw new InvalidDataException("附身滑动中提前放行起跳。");
        if (late.Failure(11120) != "transform-unstable" ||
            late.Observe(far, 11300, 11310) || late.Observe(far, 11600, 11610) ||
            late.Observe(null, 11700, 11710) || late.Observe(far, 11800, 11810) ||
            late.Observe(far, 12100, 12110) || late.Observe(far, 12400, 12410) ||
            !late.Observe(far, 12500, 12510))
            throw new InvalidDataException("附身后失定位未重新累计落点稳定时间。");

        var lost = new TransformProgress(1000, origin);
        if (lost.Observe(far, 1100, 1110) || lost.Observe(far, 1300, 1310) ||
            lost.Observe(far, 2200, 2210) || lost.Observe(null, 2600, 2610) ||
            lost.Failure(lost.Deadline) != "transform-position-lost" ||
            lost.Observe(far, lost.Deadline, lost.Deadline))
            throw new InvalidDataException("没有连续新鲜坐标时不应确认附身。");
        foreach (var reason in new[] { "transform-not-ready", "transform-position-lost", "transform-unconfirmed", "transform-unstable" })
            if (ExecutionDiagnostics.Reason(reason) == null || ("failure:" + reason).Length > 40)
                throw new InvalidDataException("附身诊断回执无效。");
        Console.WriteLine("Transform: stationary jitter, stale fixes, late displacement, sliding, loss and stable landing passed.");
    }
}
