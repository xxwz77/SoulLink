using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    private static void VerifyRegionDrawer()
    {
        int click = TeleportTiming.TeyvatDirectClickOrZoomReadyAfterClickMs;
        int drag = TeleportTiming.TeyvatDragReadyAfterClickMs;
        if (drag <= click || RegionWaitMs(0, false) != click ||
            RegionWaitMs(click - .25, false) != 1 || RegionWaitMs(click, false) != 0 ||
            RegionWaitMs(click, true) != drag - click || RegionWaitMs(drag + 1, true) != 0)
            throw new InvalidDataException("切区后的缩放、点击和拖动没有共用正确的按下时间。");

        Point label = new(1372, 142);
        if (SameRegionHit(null, label) || !SameRegionHit(label, new(1376, 142)) ||
            SameRegionHit(label, new(1377, 142)) || SameRegionHit(new Point(1550, 42), new(1550, 42)) ||
            SameRegionHit(label, new(1672, 142)))
            throw new InvalidDataException("区域抽屉未能排除移动选项、标题或其他列。");
    }
}
