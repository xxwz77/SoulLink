using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class MapZoom
{
    internal static void Verify()
    {
        for (int y = Top; y <= Bottom; y++)
            if (SliderY(Level(y)) != y) throw new InvalidDataException($"地图滑块换算误差 {y}。");
        if (Level(464) != 1 || Level(616) != 6 || SliderY(4.4) != 566 || !Reached(567, 566) ||
            Reached(568, 566) || !Reached(569, 566, WheelTolerance) || Reached(570, 566, WheelTolerance) ||
            !Reached(570, 566, SliderTolerance) || Reached(571, 566, SliderTolerance) ||
            Reached(567, 566, SliderTolerance, 4.4) || Reached(0, 468, SliderTolerance))
            throw new InvalidDataException("地图缩放范围、精度或图标可见上限异常。");

        var zoom = new MapZoom();
        if (zoom.WheelNotches(580, 556) != 10 || zoom.WheelNotches(556, 580) != -10 ||
            zoom.WheelNotches(580, 554) != 0 || WheelCount(1.11, .2) != 0 ||
            zoom.TrimNotches(580, 580, 560) != 0 || zoom.TrimNotches(580, 555, 560) != -2 ||
            zoom.TrimNotches(580, 579, 550) != 10)
            throw new InvalidDataException("滚轮方向、格数限制或二次修正异常。");

        zoom.Observe(580, 582, 1);
        zoom.Observe(580, 580, 10);
        zoom.Observe(580, 556, 0);
        if (zoom.Step != InitialStep) throw new InvalidDataException("滚轮无响应或反向移动污染步距。");
        zoom.Observe(580, 556, 10);
        double expected = InitialStep * .7 + (24 * 5.0 / 144 / 10) * .3;
        zoom.Observe(556, 568, -10);
        expected = expected * .3 + (12 * 5.0 / 144 / 10) * .7;
        if (Math.Abs(zoom.Step - expected) > 1e-9 || new MapZoom().Step != InitialStep)
            throw new InvalidDataException("滚轮实测步距或跨窗口校准隔离异常。");

        zoom.ObserveDrag(510, 510, 514);
        zoom.ObserveDrag(510, 508, 480);
        zoom.ObserveDrag(612, 612, 610);
        if (zoom.DragTarget(510) != 508 || zoom.DragTarget(468) != 468 || zoom.DragTarget(612) != 612 ||
            new MapZoom().DragTarget(510) != 510)
            throw new InvalidDataException("滑块偏差校准、离群值或端点处理异常。");

        VerifyMotion();
        Console.WriteLine("Map zoom: slider coordinates, wheel calibration, click limit and render timing passed.");
    }

    private static void VerifyMotion()
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        image.Set(302, 384, new Vec3b(0, 0, 15));
        var start = TeleportMotion.Sample(image)!;
        var dense = TeleportMotion.Sample(image, lowContrast: true)!;
        if (start.Length != 12 || dense.Length != 48 || start[0].Item2 != 15 || TeleportMotion.Flat(start, 10) ||
            !TeleportMotion.Flat(dense, 0) || TeleportMotion.Threshold(10, true) != 3 ||
            TeleportMotion.Threshold(2, true) != 1)
            throw new InvalidDataException("地图颜色采样网格、对比度或地下阈值异常。");

        var two = (Vec3b[])start.Clone();
        two[1] = two[2] = new Vec3b(4, 0, 0);
        var three = (Vec3b[])two.Clone();
        three[3] = new Vec3b(0, 4, 0);
        if (TeleportMotion.CloseCount(start, two, 3) != 10 || TeleportMotion.CloseCount(start, three, 3) != 9 ||
            TeleportMotion.CloseCount(two, three, 4) != 12)
            throw new InvalidDataException("地图移动采样判定异常。");

        var large = new SliderSettle(start, 1.2, false);
        if (large.Ready(two, 10, true) || large.CheckHandle(59) || !large.CheckHandle(60) ||
            large.Ready(three, 80, false) || large.CheckHandle(81) || large.Ready(two, 110, true) ||
            large.Ready(three, 164, true) || !large.Ready(three, 165, true) ||
            large.Expired(379) || !large.Expired(380))
            throw new InvalidDataException("大幅缩放未按移动起点重新计时，或停稳确认过早。");

        var small = new SliderSettle(start, .3, false);
        if (small.Expired(199) || !small.Expired(200) || small.Ready(start, 60, true) ||
            small.Ready(start, 80, true) || small.Ready(null, 90, false) || small.Ready(start, 100, true) ||
            small.Ready(start, 125, true) || !small.Ready(start, 145, true))
            throw new InvalidDataException("地图无明显变化时滑块补读或掉帧重置异常。");

        var flat = new SliderSettle(new Vec3b[12], .5, false);
        if (flat.CheckHandle(60) || flat.Ready(start, 0, false) || flat.Ready(two, 30, false) ||
            !flat.Ready(start, 45, false) || flat.Expired(209) || !flat.Expired(210))
            throw new InvalidDataException("低对比度地图缩放出现额外移动等待或未确认停稳。");
    }
}
