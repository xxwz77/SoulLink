using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    private static void VerifyOpeningLayer()
    {
        var button = new Point(1843, 699);
        var slider = new Point(47, 541);
        var below = new LayerControls(null, button, false);
        var above = below with { SurfaceSelected = true };
        var transition = new SurfaceTransition(null);
        bool Blocked(Point? handle, LayerControls layer) =>
            !transition.Observe(handle, layer, out var click) && click == null;

        if (!Blocked(slider, below) || !Blocked(null, default) || !Blocked(slider, below) ||
            !Blocked(new Point(47, 540), below) || !Blocked(slider, below) ||
            !Blocked(slider, below with { Surface = new Point(1843, 690) }) || !Blocked(slider, below) ||
            transition.Observe(slider, below, out var action) || action != button ||
            !Blocked(slider, below) || !Blocked(slider, default) ||
            !transition.Observe(slider, above, out action) || action != null || transition.Pending)
            throw new InvalidDataException("开图切层未能排除缺帧、滑块或按钮移动、重复点击及未确认的地表。");

        using var patch = new Mat(80, 80, MatType.CV_8UC3, Scalar.Black);
        var center = new Point(40, 40);
        Cv2.Circle(patch, center, 31, new Scalar(255, 242, 155), 3);
        if (SurfaceHighlighted(patch, center)) throw new InvalidDataException("仅凭浅色悬停外圈确认了地表。");
        Cv2.Rectangle(patch, new Rect(35, 53, 11, 5), new Scalar(172, 127, 22), -1);
        if (!SurfaceHighlighted(patch, center)) throw new InvalidDataException("漏判了悬停中的地表选中状态。");
        Cv2.Circle(patch, center, 31, Scalar.White, 5);
        if (SurfaceHighlighted(patch, center)) throw new InvalidDataException("把白色外圈误判为地表。");
    }
}
