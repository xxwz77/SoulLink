using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    internal static void VerifyWeakTerrain()
    {
        var line = new RouteSegment(new(100, 0), new(0, 0), 1.6);
        WaterCourse Trained(double start = 100)
        {
            var course = new WaterCourse(line, 2.6, SeatMotion.Normal);
            for (int i = 0; i <= 3; ++i)
                course.Observe(new(new(start - 2 * i, 0), 0, SeatMotion.Normal, 0), i * 300, true, 0);
            return course;
        }

        var water = Trained();
        var diagonal = new WaterCourse(line, 1.35, SeatMotion.Normal);
        for (int i = 0; i <= 3; i++)
            diagonal.Observe(new(new(100 - 2 * i, 0), -45, SeatMotion.Normal, 0), i * 300, true, 0, 45);
        if (!diagonal.SameInput(45) || diagonal.SameInput(0) || diagonal.SameInput(null))
            throw new InvalidDataException("水面速度未绑定到实际按键方向。");
        diagonal.Observe(new(new(92, 0), 0, SeatMotion.Normal, 0), 1200, true, 0);
        if (diagonal.HasSpeed) throw new InvalidDataException("水面切换方向后未重新测速。");
        foreach (int sign in new[] { -1, 1 })
        {
            var controlled = Trained();
            double heading = sign * 5;
            int turns = 0;
            WorldPoint predicted = default;
            for (int t = 1000; t <= 8100; t += 100)
            {
                if (!controlled.Predict(t, heading, SeatMotion.Normal, out predicted, steer: true))
                    throw new InvalidDataException($"水面循线在 {t} 提前中断。");
                if (controlled.TrimDegrees != 0)
                {
                    if (t < 1200 || controlled.TrimDegrees != -sign * 5)
                        throw new InvalidDataException("单帧或反向水面纠偏。");
                    turns++;
                    heading += controlled.TrimDegrees;
                }
            }
            if (turns != 1 || Math.Abs(predicted.Y) > .25 ||
                controlled.Predict(8200, heading, SeatMotion.Normal, out _, steer: true))
                throw new InvalidDataException("水面纠偏后反复转向或超出原有距离上限。");
        }
        var blocked = Trained();
        if (Trained().Predict(1400, 5, SeatMotion.Normal, out _, steer: true))
            throw new InvalidDataException("水面转向使用了过期的测速样本。");
        for (int t = 1000; t <= 1700; t += 100)
            if (!blocked.Predict(t, 5, SeatMotion.Normal, out _, steer: true) ||
                t != 1200 && blocked.TrimDegrees != 0)
                throw new InvalidDataException("未确认水面转向时重复发送。");
        if (blocked.Predict(1800, 5, SeatMotion.Normal, out _, steer: true))
            throw new InvalidDataException("未确认转向后仍在推算。");
        var jitter = Trained();
        for (int t = 1000; t < 2300; t += 100)
            if (!jitter.Predict(t, t % 200 == 0 ? 5 : -5, SeatMotion.Normal, out _, steer: true) ||
                jitter.TrimDegrees != 0)
                throw new InvalidDataException("三角形抖动导致反复纠偏。");
        Console.WriteLine("Water steering: ±5° feedback, 48-unit cap, jitter and failed turn cutoff passed.");
        if (!water.Predict(1500, 0, SeatMotion.Normal, out var first) || first.DistanceTo(new(90, 0)) > .01)
            throw new InvalidDataException("弱纹理水面未延续已测直行速度。");
        double firstRadius = water.Uncertainty;
        if (!water.Predict(2100, 0, SeatMotion.Normal, out var second) || water.Uncertainty <= firstRadius ||
            !water.Plausible(second, new(87, .5)) || water.Plausible(second, new(70, 1)) ||
            water.Plausible(second, new(87, 7)) || water.Predict(2200, 18, SeatMotion.Normal, out _) ||
            water.Predict(9000, 0, SeatMotion.Normal, out _))
            throw new InvalidDataException("推算误差半径、地形重获或总距离限制异常。");

        var snow = Trained();
        if (!snow.Predict(1350, 0, SeatMotion.Normal, out _, snow: true) ||
            snow.Predict(1800, 0, SeatMotion.Normal, out _, snow: true) ||
            Trained(16).Predict(1400, 0, SeatMotion.Normal, out _))
            throw new InvalidDataException("雪雾或末端的短距离限制无效。");
        water.Observe(new(second, 0, SeatMotion.Normal, 0, 450), 2200, false, 0);
        if (water.Predict(2300, 0, SeatMotion.Normal, out _))
            throw new InvalidDataException("等待重新定位后仍使用过期速度。");

        using var minimap = new Mat(320, 400, MatType.CV_8UC3, new Scalar(175, 135, 58));
        if (WaterCourse.Classify(minimap, false, out bool initiallyVeiled) != WeakTerrain.Water || initiallyVeiled)
            throw new InvalidDataException("模拟水面未识别。");
        minimap.SetTo(new Scalar(228, 220, 211));
        if (WaterCourse.Classify(minimap, false, out bool veiled) != WeakTerrain.None || !veiled)
            throw new InvalidDataException("完全遮蔽的纯色雪雾不能授权继续前进。");
        var area = SeatVision.MiniMap;
        for (int y = area.Y; y < area.Bottom - 6; y += 6)
        for (int x = area.X; x < area.Right - 6; x += 6)
            if (((x - area.X + y - area.Y) / 6 & 1) == 0)
                Cv2.Rectangle(minimap, new Rect(x, y, 6, 6), new Scalar(234, 226, 217), -1);
        if (WaterCourse.Classify(minimap, false, out veiled) != WeakTerrain.Snow || veiled)
            throw new InvalidDataException("留有浅纹理的雪雾未要求较短推算。");

        const int zoom = 480;
        var point = new WorldPoint(2330, 9650);
        var mapPoint = SeatMapFeatures.ImagePoint(point, 256);
        double scale = .25 / SeatMapDrag.PixelsPerUnit(zoom);
        var map = new MapTransform(scale, 0, mapPoint.X - 950 * scale, mapPoint.Y - 530 * scale);
        using var overview = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(125, 101, 85));
        void Arrow(int x, int y) => Cv2.FillPoly(overview,
            new[] { new[] { new Point(x, y - 20), new Point(x + 16, y + 14), new Point(x, y + 6), new Point(x - 16, y + 14) } },
            new Scalar(245, 222, 5));
        Arrow(950, 530);
        var anchor = SeatTeleport.ReadPlayerMapFix(overview, map, zoom, point, 26);
        if (anchor is not { } fix || fix.Point.DistanceTo(point) > 3 ||
            !SeatTeleport.ConfirmPlayerMapFix(fix, fix with { Point = new(fix.Point.X + 1, fix.Point.Y) }) ||
            SeatTeleport.ConfirmPlayerMapFix(fix, fix with { Point = new(fix.Point.X + 4, fix.Point.Y) }) ||
            SeatTeleport.ConfirmPlayerMapFix(fix, fix with { Scale = fix.Scale * 1.05 }) ||
            SeatTeleport.ReadPlayerMapFix(overview, map, 615, point, 26) != null ||
            SeatTeleport.ReadPlayerMapFix(overview, map, zoom, new(point.X + 70, point.Y), 26) != null)
            throw new InvalidDataException("大地图校准接受低分辨率、跳变或不匹配的坐标。");
        Arrow(992, 530);
        if (SeatTeleport.ReadPlayerMapFix(overview, map, zoom, point, 26) != null)
            throw new InvalidDataException("大地图中多个同色角色箭头未被拒绝。");
        overview.SetTo(new Scalar(125, 101, 85));
        Cv2.Rectangle(overview, new Rect(938, 517, 24, 26), new Scalar(245, 222, 5), -1);
        if (SeatTeleport.ReadPlayerMapFix(overview, map, zoom, point, 26) != null)
            throw new InvalidDataException("不能仅凭大地图颜色做坐标校准。");
        Console.WriteLine("Weak terrain confidence, shore recovery bounds and two-frame player map calibration passed.");
    }
}
