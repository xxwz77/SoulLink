using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    internal static void VerifyOpenAndArea()
    {
        var gate = new MapOpenGate();
        if (gate.RequiredMs != 0 || gate.World(0) || !gate.World(16))
            throw new InvalidDataException("开图前应连续确认主界面，已有地图不应重复按键。");
        gate.Pressed(20);
        int allowed = 20 + Math.Max(TeleportTiming.SwallowProbeMs, TeleportTiming.RepressGapMs);
        if (gate.RequiredMs != TeleportTiming.BigMapInputReadyDelayMs ||
            gate.World(21) || gate.World(allowed - 1))
            throw new InvalidDataException("开图吞键检测过早，或首帧输入保护丢失。");

        gate.Interrupted();
        if (gate.World(allowed) || !gate.World(allowed + 15))
            throw new InvalidDataException("缺帧后不应凭单帧补按开图。");
        gate.Pressed(allowed + 15);
        long mapAt = allowed + 15 + 419;
        if (gate.Presses != 2 || gate.Canvas(mapAt) != 0 || gate.RequiredMs < 220 ||
            gate.Canvas(mapAt + 200) != 200 || gate.RequiredMs < 220 || gate.World(mapAt + 210) ||
            gate.Canvas(mapAt + 220) != 0 || gate.RequiredMs < 220)
            throw new InvalidDataException("补按后地图曾短暂消失，应重新确认地图持续可见。");
        gate.Interrupted();
        if (gate.Canvas(mapAt + 600) != 0 || gate.RequiredMs < 220)
            throw new InvalidDataException("画面中断后未重新计时确认补按结果。");
        gate.Pressed(mapAt + 700);
        if (gate.Canvas(mapAt + 700 + 420) != 0 || gate.RequiredMs != TeleportTiming.BigMapInputReadyDelayMs)
            throw new InvalidDataException("补按 420 毫秒后才首次命中地图时仍在等待二次确认。");

        gate.Interrupted();
        if (gate.World(mapAt+701) || gate.World(mapAt+700+allowed-20) || !gate.World(mapAt+700+allowed+250))
            throw new InvalidDataException("连续吞键后应拉开补按间隔");
        using var patch = new Mat(64, 96, MatType.CV_8UC3, Scalar.Black);
        if (PaimonLit(patch)) throw new InvalidDataException("全黑画面误判为派蒙图标。");
        patch.Set(32, 67, new Vec3b(143, 196, 233));
        if (!PaimonLit(patch)) throw new InvalidDataException("快速开图未识别到主界面派蒙像素。");
        patch.Set(32, 67, new Vec3b(143, 196, 200));
        if (PaimonLit(patch)) throw new InvalidDataException("派蒙局部变暗后不应开启快速开图。");
        VerifyRegionDrawer();
    }
}
