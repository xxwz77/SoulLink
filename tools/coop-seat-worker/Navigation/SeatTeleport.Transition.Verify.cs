using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    private static void VerifyZoomRecovery()
    {
        static void Check(bool ok)
        {
            if (!ok) throw new InvalidDataException("滚轮、实测滑块中心或地图重试不符合预期。");
        }
        static (int Wheel, int Drag) Run(int target, int[] reads, int[] feedback, double? cap = null)
        {
            int wheels = 0, drags = 0, i = 0;
            ZoomReading Sample(int y) => new(new(45 + i++, y), null, false);
            var actual = AdjustZoomAsync(target, cap, new MapZoom(),
                () => Task.FromResult(Sample(reads[i])),
                count => { Check(Math.Abs(count) is > 0 and <= 10); wheels++; return Task.CompletedTask; },
                (from, aim, end, retry) =>
                {
                    Check(from.Handle.X == 45 + i - 1 && retry == (drags == 1) && aim == end);
                    return Task.FromResult(Sample(feedback[drags++]));
                }).GetAwaiter().GetResult();
            Check(MapZoom.Reached(actual, target, MapZoom.SliderTolerance, cap));
            return (wheels, drags);
        }
        Check(Run(510, [510], []) == (0, 0));
        Check(Run(510, [518, 510], []) == (1, 0));
        Check(Run(510, [518, 518], [510]) == (1, 1));
        Check(Run(510, [518, 521], [510]) == (1, 1));
        Check(Run(510, [532, 524, 519], [510]) == (2, 1));
        Check(Run(510, [608], [608, 510]) == (0, 2));
        Check(Run(510, [608], [510], MapZoom.Level(510)) == (0, 1));
        using (TeleportTiming.Enter(TeleportSettings.Defaults with { EnableWheelZoom = false }))
            Check(Run(510, [518], [510]) == (0, 1));
        try { Run(510, [608], [608, 608]); Check(false); }
        catch (NavigationFailure e) when (e.ReasonCode == "zoom-missed") { }
        var failure = new NavigationFailure("slider") { ReasonCode = "zoom-unseen" };
        Check(CanRetrySelection(failure, 1, false) && CanRetrySelection(failure, 2, false) &&
            !CanRetrySelection(failure, 3, false) && !CanRetrySelection(failure, 1, true) &&
            !CanRetrySelection(new NavigationFailure("other"), 1, false));
        Console.WriteLine("Zoom: wheel, measured slider, redrag, disabled wheel, selection retries passed.");
    }

    internal static void VerifyTransition()
    {
        using var normal = TeleportTiming.Enter(TeleportSettings.Defaults);
        if (TeleportTiming.ClickPreDownMs != 6 || TeleportTiming.ClickHoldMs != 20 ||
            TeleportTiming.DragPreHoldMs != 25 || TeleportTiming.DragStep0HoldMs != 35 ||
            TeleportTiming.DragStepIntervalMs != 5 || TeleportTiming.DragMinBrakeHoldMs != 100 ||
            TeleportTiming.WheelPreScrollDelayMs != 10 || TeleportTiming.WheelNotchIntervalMs != 10 ||
            TeleportTiming.WheelSettleMs != 75 || TeleportTiming.FadeFirstPollMs != 60 ||
            TeleportTiming.RepressGapMs != 280 || TeleportTiming.ConfirmPollMs != 20)
            throw new InvalidDataException("默认传送操作时序不匹配。");
        VerifyZoomRecovery();
        if (MapZoom.WheelCount(.6, .1) != 6 || MapZoom.WheelCount(2, .1) != 0 ||
            MapZoom.WheelCount(1, .05) != 0 ||
            !double.IsFinite(ZoomCost(567, 527, .1)) ||
            ZoomCost(567, 527, .1) <= ZoomCost(535, 527, .1))
            throw new InvalidDataException("滚轮和滑块的缩放选择或耗时估算异常。");
        // One pixel of wheel tolerance must never relax the layer ceiling
        // in the plan, or create a redundant scroll at a directly usable pin.
        foreach (int thumb in new[] { 509, 510, 511 })
        {
            var zero = new WorldPoint(0, 0);
            var near = ChooseRoute(null, zero, zero, thumb, new(510, 0), true,
                null, false, null, null, null, MapZoom.InitialStep, null);
            if (near.Travel != thumb || near.Final != Math.Min(thumb, 510) ||
                near.Zooms != 0 || near.Pans != 0 || near.SwitchRegion)
                throw new InvalidDataException("分层传送的近点缩放越界或出现多余操作。");
        }
        var custom = TeleportSettings.Parse("""
            {"OperationDelayScale":0.2,"RecognitionDelayScale":3,"EnableWheelZoom":false,"UseFastOpenMap":true}
            """u8.ToArray());
        using (TeleportTiming.Enter(custom))
        {
            if (TeleportTiming.DragStepIntervalMs != 1 || TeleportTiming.FadeFirstPollMs != 120 ||
                TeleportTiming.EnableWheelZoom || !TeleportTiming.FastOpenMap ||
                MapZoom.WheelCount(.6, .1) != 0 || ZoomCost(567, 567, .1) != 0 ||
                !double.IsFinite(ZoomCost(567, 527, .1)))
                throw new InvalidDataException("未能独立读取输入与识别配置。");
        }
        if (TeleportTiming.DragStepIntervalMs != 5 || TeleportTiming.FastOpenMap)
            throw new InvalidDataException("不同传送任务间配置互相影响。");
        foreach (bool direct in new[] { true, false })
        {
            var gate = new ConfirmGate(direct);
            int expected = direct ? 3 : 4;
            for (int i = 1; i <= expected; i++)
            {
                var time = i * TeleportTiming.RepressGapMs;
                if (gate.Observe(time - 1, true, 4, false) || !gate.Observe(time, true, 4, false))
                    throw new InvalidDataException("传送补按间隔未按实际输入计算。");
                gate.Pressed(time);
            }
            if (gate.Observe((expected + 1) * TeleportTiming.RepressGapMs, true, 0, false))
                throw new InvalidDataException("补按超过快路径或普通路径上限。");
        }
        foreach (var item in new[] { (false, 20d), (true, 0d), (true, 14d) })
        {
            var gate = new ConfirmGate(false);
            if (gate.Observe(100, true, 0, false) || gate.Observe(280, false, item.Item2, item.Item1) ||
                gate.Observe(380, true, 1, false) || gate.Observe(590, true, 1, false))
                throw new InvalidDataException("面板消失或画面切换后触发了补按。");
        }
        var closed = new ConfirmGate(false);
        if (ObservedTransition(true, false, 50) || ObservedTransition(false, false, 19) ||
            !ObservedTransition(false, false, 20) || !ObservedTransition(false, true, 1) ||
            closed.ReturnedWithoutTransition(0, true) || closed.ReturnedWithoutTransition(200, true) ||
            closed.ReturnedWithoutTransition(250, false) || closed.ReturnedWithoutTransition(300, true) ||
            !closed.ReturnedWithoutTransition(580, true))
            throw new InvalidDataException("普通关图与传送过渡的重试边界不正确。");
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        if (TransitionImage(frame).Loading) throw new InvalidDataException("空白采集面被误判为传送。");
        frame.SetTo(Scalar.All(31));
        if (!TransitionImage(frame).Loading) throw new InvalidDataException("未识别暗色加载页。");
        frame.SetTo(Scalar.All(236));
        if (!TransitionImage(frame).Loading) throw new InvalidDataException("未识别亮色加载页。");
        frame.SetTo(Scalar.All(144));
        if (TransitionImage(frame).Loading) throw new InvalidDataException("普通地图被误判为加载页。");
        frame.SetTo(new Scalar(155, 34, 12));
        if (TransitionImage(frame).Loading) throw new InvalidDataException("纯色深蓝转场被误判为读条。");
        frame.SetTo(Scalar.All(33));
        Cv2.Rectangle(frame, new Rect(480, 80, 480, 540), new Scalar(85, 0, 0), -1);
        if (TransitionImage(frame).Loading) throw new InvalidDataException("深色彩色场景被误判为加载页。");
    }
}
