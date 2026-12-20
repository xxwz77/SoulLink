using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    private static void VerifyChoiceRows()
    {
        using var vision = new SeatVision(AppContext.BaseDirectory);
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        var assets = Path.Combine(AppContext.BaseDirectory, "GameTask/QuickTeleport/Assets/1920x1080");
        using var slider = Cv2.ImDecode(File.ReadAllBytes(Path.Combine(assets, "MapScaleButton.png")), ImreadModes.Color);
        using var icon = Cv2.ImDecode(File.ReadAllBytes(Path.Combine(assets, "TeleportWaypoint.png")), ImreadModes.Color);
        using var compass = GameVision.Load("RecognitionObject", "MapCompass.png");
        Paste(slider, 48, 540);
        Paste(compass, 1840, 1014);
        Paste(icon, 1299, 800);
        const string kind = "TeleportWaypoint";
        if (vision.TeleportChoice(frame, kind, null, out bool ambiguous) != null || ambiguous)
            throw new InvalidDataException("无文字的地图图标被当作传送候选。");

        Row(500);
        if (vision.TeleportChoice(frame, kind, false, out ambiguous) != new Point(1385, 500) || ambiguous ||
            vision.TeleportChoice(frame, kind, true, out ambiguous) != null || !ambiguous)
            throw new InvalidDataException("单个地表候选被地图图标遮蔽或误选为地下锚点。");
        Row(565);
        if (vision.TeleportChoice(frame, kind, null, out ambiguous) != null || !ambiguous)
            throw new InvalidDataException("无文字的地图图标掩盖了同类传送候选。");

        void Paste(Mat image, int x, int y)
        {
            using var tile = new Mat(frame, new Rect(x - image.Width / 2, y - image.Height / 2, image.Width, image.Height));
            image.CopyTo(tile);
        }

        void Row(int y)
        {
            // Keep the bare icon the best match and the surface badge area dark.
            using var dim = new Mat();
            icon.ConvertTo(dim, MatType.CV_8UC3, .65);
            Cv2.Rectangle(dim, new Rect(0, 0, 3, 3), Scalar.White, -1);
            Paste(dim, 1299, y);
            Cv2.Rectangle(frame, new Rect(1330, y - 8, 80, 16), Scalar.White, -1);
        }
    }

    internal static void VerifyConfirmation()
    {
        var hit = new Marker(new(970, 540), false);
        if (!CanConfirmDirectly(hit, true, false, null) ||
            CanConfirmDirectly(hit, false, false, null) ||
            CanConfirmDirectly(hit, true, true, null) ||
            CanConfirmDirectly(hit, true, false, SeatMapLayer.ScepterHall) ||
            CanConfirmDirectly(hit with { Locked = true }, true, false, null) ||
            CanConfirmDirectly(hit with { Inferred = true }, true, false, null))
            throw new InvalidDataException("传送直达未能排除未解锁、遮挡或邻近目标。");

        if (SeatVision.ChoiceName(" 传送 锚点", "TeleportWaypoint") != "传送锚点" ||
            SeatVision.ChoiceName("七天神像 - 冰", "Goddess") != "七天神像冰" ||
            SeatVision.ChoiceName("新月神像", "Goddess") != "新月神像" ||
            SeatVision.ChoiceName("新月神像", "TeleportWaypoint") != null ||
            SeatVision.ChoiceName("传送锚点", "Goddess") != null ||
            SeatVision.ChoiceName("临时传送锚点", "TeleportWaypoint") != null ||
            SeatVision.ChoiceName("添加标记", "TeleportWaypoint") != null)
            throw new InvalidDataException("传送候选混淆了图标种类、其他标记或相似名称。");

        VerifyChoiceRows();
        var row = new ChoiceRow(new(1385, 550), "传送锚点");
        int sample = TeleportTiming.OptionListRetryDelayMs, gap = TeleportTiming.OptionListReclickGapMs;
        var choices = new ChoiceSequence();
        if (choices.Observe(row, 0) != ChoiceStep.Observe ||
            choices.Observe(row, sample) != ChoiceStep.Select ||
            choices.Observe(row, sample + 1) != ChoiceStep.Observe ||
            choices.Observe(row, sample + gap - 1) != ChoiceStep.Observe ||
            choices.Observe(row, sample + gap) != ChoiceStep.Retry ||
            choices.Observe(row, sample + 2 * gap) != ChoiceStep.Observe ||
            choices.Observe(row, sample + 3 * gap) != ChoiceStep.Observe ||
            choices.Observe(row with { Center = new(1385, 610) }, sample + 4 * gap) != ChoiceStep.Reject ||
            choices.Observe(row with { Text = "其他" }, sample + 5 * gap) != ChoiceStep.Reject)
            throw new InvalidDataException("传送候选补点未限制次数、时间或行变化。");
        var slowOcr = new ChoiceSequence();
        slowOcr.Observe(row, 0);
        slowOcr.Observe(row, sample);
        slowOcr.Clicked(sample + 250);
        if (slowOcr.Observe(row, sample + gap) != ChoiceStep.Observe ||
            slowOcr.Observe(row, sample + gap + 150) != ChoiceStep.Observe ||
            slowOcr.Observe(row, sample + gap + 250) != ChoiceStep.Retry)
            throw new InvalidDataException("识别耗时被错误计为两次候选点选之间的等待。");
        choices.Interrupt();
        if (choices.Observe(row, sample + 6 * gap) != ChoiceStep.Reject)
            throw new InvalidDataException("候选消失后不得继续点击。");

        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        using var caption = GameVision.Load("RecognitionObject", "TeleportLabel.png");
        var center = new Point(1689, 1008);
        using var label = new Mat(frame, new Rect(center.X - caption.Width / 2, center.Y - caption.Height / 2,
            caption.Width, caption.Height));
        caption.CopyTo(label);
        if (!SeatVision.PlainTeleportCaption(frame, center))
            throw new InvalidDataException("标准传送按钮文字未通过核验。");
        Cv2.Rectangle(frame, new Rect(center.X - 52, center.Y - 10, 17, 20), Scalar.White, -1);
        if (SeatVision.PlainTeleportCaption(frame, center))
            throw new InvalidDataException("包含额外字符的按钮被当成传送。");
    }
}
