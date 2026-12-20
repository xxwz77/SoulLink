using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    // No GameWindow, input, WGC capture or overlay thread. Exercise the real
    // HUD matcher and the scope inherited by the nested battle executor.
    private static void VerifyActionFrames()
    {
        var source = new GameWindow.ActionFrameSource();
        using var hud = new GameHud();
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        void Icon(string name, int x, int y)
        {
            using var src = GameVision.Load("RecognitionObject", name);
            using var box = new Mat(frame, new Rect(x, y, src.Width, src.Height));
            src.CopyTo(box);
        }
        Icon("MainUI.png", 20, 20);
        Icon("CharacterHud.png", 1822, 38);
        Point[] arrow = [new(178, 124), new(158, 134), new(162, 124), new(158, 114)];
        Cv2.FillPoly(frame, [arrow], new Scalar(250, 220, 25));
        if (!hud.Visible(frame)) throw new InvalidDataException("动作主界面验证样本不可用。");
        int shown = 0, hidden = 0;
        long offered = 0, received = 0;
        bool borrowed = true;
        void Send() => source.Offer(frame, offered = Environment.TickCount64 - 1);
        ExecutionContext? delayed;
        using (ObserveActionFrames(source, (image, at) =>
        {
            shown++;
            received = at;
            borrowed &= ReferenceEquals(frame, image);
        }, () => hidden++))
        {
            delayed = ExecutionContext.Capture();
            source.Offer(frame, 0);
            source.Offer(frame, Environment.TickCount64 - 300);
            source.Offer(frame, Environment.TickCount64 + 1000);
            using (source.Pause()) Send();
            if (shown != 0 || hidden != 0) throw new InvalidDataException("动作帧时间或导航隔离失败。");
            Task.Run(Send).GetAwaiter().GetResult();
            if (shown != 1 || received != offered || !borrowed) throw new InvalidDataException("战斗未沿用原主界面帧。");
            using (source.Observe((_, _) => throw new InvalidOperationException())) Send();
            Send();
            frame.Set(50, 768, new Vec3b(255, 255, 255));
            frame.Set(50, 790, new Vec3b(0, 255, 255));
            Send();
            Cv2.Rectangle(frame, new Rect(0, 0, 920, 1080), Scalar.All(45), -1);
            Send();
            if (shown != 2 || hidden != 2) throw new InvalidDataException("动作期间非主界面未清除标记。");
            Cv2.FillPoly(frame, [arrow], new Scalar(250, 220, 25));
            if (hud.Visible(frame)) throw new InvalidDataException("仅凭小地图信号错误接纳了遮挡画面。");
        }
        Send();
        if (delayed != null) ExecutionContext.Run(delayed, _ => Send(), null);
        if (shown != 2 || hidden != 2) throw new InvalidDataException("动作结束后仍在转送画面。");
    }
}
