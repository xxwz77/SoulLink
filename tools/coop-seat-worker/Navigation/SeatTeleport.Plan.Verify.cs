using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    internal static void VerifyPlan()
    {
        using var defaults = TeleportTiming.Enter(TeleportSettings.Defaults);
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidDataException("地图路径规划校验失败 · " + message);
        }

        static MapRoute FromOrigin(WorldPoint target, int slider, int primary, int secondary = 0,
            Func<WorldPoint, int, int?>? features = null, TeleportSafeArea? area = null) =>
            ChooseRoute(null, new(0, 0), target, slider, new(primary, secondary), false, "须弥",
                false, null, area, null, MapZoom.InitialStep, features);

        int waypoint = MapZoom.SliderY(4.4);
        var pin = new SeatTeleportPoint("TeleportWaypoint", "须弥", new(0, 0), new(1, 0));
        var other = pin with { Type = "Goddess", Country = "璃月", Marker = new(30, 0) };
        Check(Limits(pin, [pin], 0) == new ClickLimits(waypoint, 0) &&
              Limits(other, [other], 0) == new ClickLimits(612, 0), "设施显示上限");
        Check(Limits(pin, [pin, other], 0) == new ClickLimits(468, waypoint) &&
              Limits(pin, [pin, other with { Type = pin.Type }], 0) == new ClickLimits(468, 0) &&
              Limits(pin, [pin, other], 1) == new ClickLimits(468, 0) &&
              Limits(pin, [pin], 2) == new ClickLimits(MapZoom.SliderY(2), 0), "跨区邻点、二次选择与重试限制");
        var custom = ParseAdjacentPins("""[null,{"x":2},{"x":20,"y":-8,"zoom":2.5}]"""u8.ToArray());
        Check(custom.Length == 1 && Limits(pin, [pin], 0, custom).Primary == MapZoom.SliderY(2.5),
            "自定义近邻点与无效条目");
        var special = pin with { Marker = new(-800, 1040) };
        Check(Limits(special, [special], 0).Primary == MapZoom.SliderY(1.5), "特殊近邻点");
        using (TeleportTiming.Enter(TeleportSettings.Defaults with { MaxZoomLevel = 3, MinZoomLevel = 2 }))
        {
            Check(Limits(pin, [pin, other], 0) == new ClickLimits(MapZoom.SliderY(2), MapZoom.SliderY(3)),
                "传送设置的可用缩放范围");
        }
        var direct = FromOrigin(new(100, 125), 510, waypoint);
        Check(direct is { Pans: 0, Zooms: 0, Travel: 510, Final: 510, SwitchRegion: false }, "近距离重复操作");
        var zoom = FromOrigin(new(0, 0), 612, waypoint);
        Check(zoom.Pans == 0 && zoom.Zooms == 1 && zoom.Final == waypoint && zoom.Travel == waypoint,
            "远景恢复可见缩放");
        var local = FromOrigin(new(2250, 0), waypoint, waypoint);
        Check(local.Pans == 1 && local.Zooms == 0, "保持当前缩放单段拖图");
        var far = FromOrigin(new(0, 7500), 468, waypoint);
        Check(far.Pans is > 1 and <= 7 && far.Travel == 612 && far.Zooms == 2 && far.Final == waypoint,
            "多段远景拖图与末尾放大");
        var choice = FromOrigin(new(1490, 0), waypoint, 468, waypoint);
        Check(choice is { Secondary: true, Pans: 0, Zooms: 0 } &&
              SelectionZooms(waypoint, false, choice.Final, choice.PrimaryLimit).SequenceEqual(new[] { waypoint, 468 }),
              "异类近邻二选及失败后再放大");
        var start = SeatMapDrag.Regions["稻妻"].Center;
        foreach (var (name, region) in SeatMapDrag.Regions)
        {
            var jump = ChooseRoute(null, null, region.Center, 490, new(waypoint, 0), false, "须弥",
                true, null, null, start, MapZoom.InitialStep, null);
            Check(jump.Region == name && jump.Pans == 0 && jump.Zooms == 0, "非目标所属区域跳板 " + name);
        }
        var poor = FromOrigin(new(2250, 0), waypoint, waypoint, features: (_, _) => 120);
        Check(poor.EstimatedMs >= local.EstimatedMs + 1200, "特征过少的落点应计入复测成本");

        Check(!TeleportSafeArea.Clear(960, 1000, 25, 8, "至冬") &&
              TeleportSafeArea.Clear(960, 1000, 25, 8, "蒙德") &&
              !TeleportSafeArea.Clear(380, 420, 25, 8) &&
              !TeleportSafeArea.Clear(1850, 400, 25, 8) &&
              !TeleportSafeArea.Clear(1730, 990, 25, 8), "地图控件遮挡");
        Check(TeleportSafeArea.CanInspect(1610, 520, "须弥", wide: true) &&
              !TeleportSafeArea.CanInspect(1610, 520, "须弥") &&
              !TeleportSafeArea.CanInspect(1810, 520, "须弥", wide: true),
              "仅独立目标可使用右侧空白区，且不能点到控件");
        Check(TeleportSafeArea.PlayerBlocks(new(4000, 0), new(0, 0), 1, 142, 540) &&
              !TeleportSafeArea.PlayerBlocks(new(40, 0), new(0, 0), 1, 142, 540), "切区后的玩家方向提示");
        double reserve = TeleportSafeArea.DragOffset(1400, 0, 612, waypoint);
        Check(reserve > 0 && reserve < TeleportSafeArea.DragOffset(1400, 0, 612, 612),
            "预留距离须考虑最后一次放大");

        // A sliced BGRA image exercises the non-contiguous row stride as well.
        using var padded = new Mat(1080, 1936, MatType.CV_8UC4, Scalar.Black);
        using var frame = new Mat(padded, new Rect(8, 0, 1920, 1080));
        Point rail = new(142, 540);
        Check(SafeClick(frame, rail) && !SafeClick(padded, rail), "未检查到有效画面时禁止点选");
        Cv2.Rectangle(frame, new Rect(96, 530, 16, 20), new Scalar(36, 208, 248, 255), -1);
        Cv2.Rectangle(frame, new Rect(780, 28, 432, 82), Scalar.White, -1);
        var scan = TeleportSafeArea.Detect(frame);
        Check(scan != null && scan.Blocked(142, 540) && scan.Blocked(820, 120) &&
              !SafeClick(frame, rail) && !SafeClick(frame, new(820, 120)) && SafeClick(frame, new(960, 540)),
              "动态玩家提示与加入世界横幅");
        var hidden = FromOrigin(new(818 / SeatMapDrag.PixelsPerUnit(waypoint), 0), waypoint, waypoint, area: scan);
        Check(hidden.Pans != 0 || hidden.Zooms != 0, "动态遮挡禁止原地点选");
    }
}
