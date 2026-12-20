using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatMapDrag
{
    // Supply independent map fixes in canvas pixels. No window, templates or input.
    internal static void VerifyFeedback()
    {
        const int slider = 533, length = Lead + 500;
        var start = new Point(805, 520);
        var target = new WorldPoint(6000, 0);
        var origin = new WorldPoint(0, 0);
        double pixels = PixelsPerUnit(slider);
        MapTransform Fix(WorldPoint at, int zoom = slider, double scaleRatio = 1)
        {
            var image = SeatMapFeatures.ImagePoint(at, 256);
            double scale = .25 / (PixelsPerUnit(zoom) * scaleRatio);
            return new(scale, 0, image.X - scale * 960, image.Y - scale * 540);
        }
        SeatMapDrag Measured()
        {
            var drag = new SeatMapDrag(origin);
            if (!drag.Observe(Fix(origin), slider, target))
                throw new InvalidDataException("未能确定地图拖动起点。");
            return drag;
        }
        void Move(SeatMapDrag drag, double x, double y = 0, bool measured = true,
            int zoom = slider, double scaleRatio = 1)
        {
            var end = new WorldPoint(drag.Center.X + x / pixels, drag.Center.Y + y / pixels);
            var contact = drag.RetryGesture ? new Point(925, 520) : start;
            drag.AdvanceGesture(contact, length, 0, slider, measured);
            if (!drag.Observe(Fix(end, zoom, scaleRatio), zoom, target))
                throw new InvalidDataException("未能接收可信的地图中心。");
        }

        var calibrated = Measured();
        var diagonal = calibrated.Gesture(420, -210, slider);
        var predicted = calibrated.Expected(diagonal.X, diagonal.Y, slider);
        if (calibrated.Expected(Lead, 0, slider) != (0, 0) ||
            Math.Abs(predicted.X - 420) > 1 || Math.Abs(predicted.Y + 210) > 1)
            throw new InvalidDataException("斜向拖动没有沿手势方向补偿起手损失。");
        if (Lead != 63 || HighZoom(588) || !HighZoom(589) ||
            calibrated.Expected(length, 0, slider).X != 470 || calibrated.Expected(length, 0, 589).X != 500)
            throw new InvalidDataException("地图拖动死区或分档斜率不正确。");
        Move(calibrated, 406);
        if (calibrated.Expected(length, 0, slider).X != 438 ||
            calibrated.Expected(length, 0, 588).X != 438 || calibrated.Expected(length, 0, 589).X != 500)
            throw new InvalidDataException("首个长拖样本未按一半权重生效，或影响了另一缩放档。");
        Move(calibrated, 406);
        if (calibrated.Expected(length, 0, slider).X != 430)
            throw new InvalidDataException("后续长拖未按四分之一权重更新。");

        foreach (int actual in new[] { 380, 545 })
        {
            var drag = Measured();
            for (int i = 0; i < 4; i++) Move(drag, actual);
            if (drag.Expected(length, 0, slider).X != 470)
                throw new InvalidDataException("异常样本改变了拖图斜率。");
        }

        var initialGuess = new SeatMapDrag(origin);
        var blind = Measured();
        var lateral = Measured();
        var drift = Measured();
        var zoomed = Measured();
        var spike = Measured();
        Move(initialGuess, 396);
        Move(blind, 396, measured: false);
        Move(lateral, 396, 240);
        Move(drift, 396, scaleRatio: 1.03);
        Move(zoomed, 396, zoom: 538);
        Move(spike, 590);
        foreach (var drag in new[] { initialGuess, blind, lateral, drift, zoomed, spike })
            if (drag.Expected(length, 0, slider).X != 470)
                throw new InvalidDataException("推算、偏移或变焦期间的位移污染了拖动校准。");

        var retry = Measured();
        Move(retry, 0);
        if (!retry.Observe(Fix(origin), slider, target) || !retry.RetryGesture ||
            retry.AllowsStart(start.X, start.Y) || retry.AllowsStart(start.X + 70, start.Y - 50) ||
            !retry.AllowsStart(start.X + 120, start.Y))
            throw new InvalidDataException("地图重读后没有保留空拖接触区。");
        Move(retry, 396);
        if (retry.RetryGesture || !retry.AllowsStart(start.X, start.Y) || retry.Expected(length, 0, slider).X != 470)
            throw new InvalidDataException("换点重拖没有复位，或影响了正常拖动校准。");
        retry.AdvanceGesture(start, Lead + 16, 0, slider, true);
        if (!retry.Observe(Fix(retry.Center), slider, target) || retry.RetryGesture)
            throw new InvalidDataException("短距离微调被误判为空拖。");

        var suspect = Measured();
        suspect.AdvanceGesture(start, 220, 0, slider, true);
        var reversed = Fix(new WorldPoint(-70 / pixels, 0));
        if (suspect.Observe(reversed, slider, target) ||
            suspect.Observe(reversed with { X = double.NaN }, slider, target) ||
            suspect.ConfirmReacquisition(Fix(suspect.Center), Fix(suspect.Center, scaleRatio: 1.04), slider) ||
            suspect.BlindSteps != 1 || suspect.Expected(length, 0, slider).X != 470)
            throw new InvalidDataException("地图反向跳动或比例不稳时采纳了错误反馈。");
        VerifyLandingFeatures();
        VerifyRunway();
    }

    private static void VerifyLandingFeatures()
    {
        const int slider = 533;
        var origin = new WorldPoint(40, -80);
        var target = new WorldPoint(840, 520);
        var samples = new List<WorldPoint>();
        int? Count(WorldPoint at, int zoom)
        {
            if (zoom != slider) throw new InvalidDataException("落点特征数使用了错误的缩放。");
            samples.Add(at);
            return samples.Count == 3 ? 260 : 259;
        }
        var selected = SelectLandingOffset(origin, target, slider, 1000, 400, Count);
        if (selected != (100, 260) || !samples.SequenceEqual(new WorldPoint[] { new(520, 280), new(680, 400), new(760, 460) }) ||
            SelectLandingOffset(origin, target, slider, 1000, 400, (_, _) => null).Offset != 400 ||
            SelectLandingOffset(origin, target, slider, 1000, 400, (_, _) => 120) != (0, 120))
            throw new InvalidDataException("稀疏落点未按原预留距离、半距、四分之一距离和中心筛选。");

        var drag = new SeatMapDrag(origin);
        var east = new WorldPoint(origin.X + 1000 / PixelsPerUnit(slider), origin.Y);
        var normal = drag.Next(east, slider, measured: true, final: slider);
        int probes = 0;
        var adjusted = drag.Next(east, slider, measured: true, final: slider,
            features: (_, _) => ++probes == 1 ? 259 : 260);
        if (probes != 2 || normal is not { } baseline || adjusted is not { } live ||
            live.X <= baseline.X || live.X > 800 || live.Y != 0 ||
            Math.Abs(live.X - Math.Min(800, (baseline.X + 1000) / 2.0)) > 1)
            throw new InvalidDataException("实测拖动未采用特征充足的半距落点，或突破了防过拖限制。");
    }

    private static void VerifyRunway()
    {
        const int slider = 533;
        var drag = new SeatMapDrag(new(0, 0));
        var edge = new Point(2, 540);
        var pin = new SeatTeleportPoint("TeleportWaypoint", "蒙德",
            new(958 / PixelsPerUnit(slider), 0), default);
        (int X, int Y) move = (3000, 0);
        if (drag.Runway([pin], slider, ref move, null, null, p => p == edge) != null ||
            drag.Runway([], slider, ref move, null, null, p => p == edge) != edge || move != (1896, 0))
            throw new InvalidDataException("长拖未避开投影图标，或终点超出窗口。");
        drag._failedStarts.Add(edge);
        if (drag.Runway([], slider, ref move, null, null, p => p == edge) != null)
            throw new InvalidDataException("长拖重复使用空拖起点。");

        foreach (var delta in new[] { (3000, 2000), (-3000, -2000), (-3000, 2000), (3000, -2000) })
        {
            move = delta;
            if (drag.Runway([], slider, ref move, null, null, _ => true) is not { } p ||
                p.X + move.X is < 22 or > 1898 || p.Y + move.Y is < 22 or > 1058 ||
                Math.Abs(move.X * delta.Item2 - move.Y * delta.Item1) > 3000 ||
                Math.Sign(move.X) != Math.Sign(delta.Item1) || Math.Abs(move.Y) < 1000)
                throw new InvalidDataException("斜向长拖夹边后方向或距离错误。");
        }
        move = (550, 0);
        if (drag.Runway([], slider, ref move, null, null, _ => true) is not { X: > 2 and < 1918, Y: > 2 and < 1078 } ||
            move != (550, 0) || EstimateSegments(3000, 0, slider).Segments != 2 ||
            EstimateSegments(0, 1200, slider).Segments != 2 || EstimateSegments(5, 0, slider).Segments != 0)
            throw new InvalidDataException("短拖没有优先选用画布内部，或长拖分段估计错误。");
        if (SeatTeleport.PanSteps(70, 0) != 3 || SeatTeleport.PanSteps(399, 0) != 9 ||
            SeatTeleport.PanSteps(1200, 1600) != 40)
            throw new InvalidDataException("拖动步数未按每 40 像素一档限制。");
        foreach (int count in new[] { 3, 9, 40 })
        {
            double previous = 0, lastStep = 1;
            for (int i = 1; i <= count; i++)
            {
                double t = SeatTeleport.PanFraction(i, count);
                if (t <= previous || t - previous >= lastStep || i == count && t != 1)
                    throw new InvalidDataException("地图拖动未逐步降速或未精确到达终点。");
                lastStep = t - previous;
                previous = t;
            }
        }
    }
}
