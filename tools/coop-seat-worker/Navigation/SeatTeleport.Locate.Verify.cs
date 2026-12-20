using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    internal static void VerifyLocate()
    {
        var at = SeatTeleportCatalog.Statue;
        var origin = SeatMapFeatures.ImagePoint(at, 256);
        var valid = new MapTransform(.25, 0, origin.X - 240, origin.Y - 135);
        if (!OverviewSearch.Accept(valid, 507) ||
            OverviewSearch.Accept(valid, 600) ||
            OverviewSearch.Accept(valid with { B = .025 }, 507) ||
            OverviewSearch.Accept(valid with { X = double.NaN }, 507) ||
            OverviewSearch.Accept(valid with { Y = 9000 }, 507) ||
            new OverviewSearch(507, at, new(double.NaN, 0), true).Valid ||
            new OverviewSearch(200, at, null, false).Valid)
            throw new InvalidDataException("大地图匹配接受了错误滑块、旋转或越界视口。");

        var enter = new SeatTeleportPoint("TeleportWaypoint", "须弥", at, at, "雨林");
        OcrWord[] label = [new("林", 1720, 995, 24, 24), new("雨", 1690, 995, 24, 24)];
        if (AreaHint([enter], label) != at ||
            AreaHint([enter, enter with { Country = "蒙德" }], label) != null ||
            AreaHint([enter with { Layer = SeatMapLayer.ScepterHall }], label) != null ||
            AreaHint([enter], [label[0]]) != null)
            throw new InvalidDataException("右下角地区先验未排除重名、地下或不完整名称。");

        using var mini = new Mat(212, 212, MatType.CV_8UC3, Scalar.Black);
        using var features = new OpeningMiniProbe();
        if (OpeningMiniFix(mini, features, at, default) != null || features.Calls != 0)
            throw new InvalidDataException("空白小地图启动了特征匹配。");
        Cv2.Rectangle(mini, new Rect(0, 0, 106, 212), Scalar.White, -1);
        if (OpeningMiniFix(mini, features, at, new CancellationToken(true)) != null || features.Calls != 0 ||
            OpeningMiniFix(mini, features, at, default) is not { } measured || measured.DistanceTo(at) > .01)
            throw new InvalidDataException("开图小地图取消或坐标换算验证失败。");
        features.Offset = 65;
        if (OpeningMiniFix(mini, features, at, default) != null)
            throw new InvalidDataException("开图小地图接受了与先验不符的远距离跳变。");
    }

    private sealed class OpeningMiniProbe : IMapFeatures
    {
        internal int Calls, Offset;
        public bool ContainsFeatures(WorldPoint at) => true;
        public void Dispose() { }
        public MapTransform? Locate(Mat gray, Mat? mask, WorldPoint? prior)
        {
            if (gray.Size() != new Size(212, 212) || mask == null || mask.At<byte>(106, 106) != 0 ||
                mask.At<byte>(106, 170) == 0 || prior is not { } expected)
                throw new InvalidDataException("小地图范围或遮罩不正确。");
            Calls++;
            var p = SeatMapFeatures.ImagePoint(expected with { X = expected.X + Offset }, 2048);
            return new(2, 0, p.X - 212, p.Y - 212);
        }
    }

    // Both the local and pipe-backed replay use the same atlas crop.
    internal static void VerifyOverviewProjection(IMapFeatures features, Mat frame, WorldPoint expected)
    {
        const int slider = 507; // 1 world unit per screen pixel in the reference crop
        WorldPoint remote = new(-6100, -5900);
        bool Accurate(OverviewSearch request) =>
            LocateMap(features, frame, search: request) is { } map && OverviewSearch.Accept(map, slider) &&
            SeatMapDrag.Position(map).DistanceTo(expected) < 9;
        if (!Accurate(new(slider, expected, null, false)) ||
            LocateMap(features, frame, search: new OverviewSearch(slider, remote, null, false)) != null ||
            !Accurate(new(slider, remote, expected, false)) ||
            !Accurate(new(slider, remote, null, true)) ||
            !Accurate(new(slider, expected, null, false)))
            throw new InvalidDataException("局部定位、备选先验、全图恢复或恢复后的局部复查失败。");
    }
}
