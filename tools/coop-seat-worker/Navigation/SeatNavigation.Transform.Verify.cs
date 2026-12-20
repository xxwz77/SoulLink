using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private static void VerifyTransform()
    {
        static Mat Render(int dx = 0, int dy = 0, double scale = 1, char key = 'T', bool lit = true)
        {
            var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(40));
            int S(int n) => (int)Math.Round(n * scale);
            int x = 1500 + dx, y = 1039 + dy;
            var center = new Point(x, y - S(39));
            Cv2.Circle(frame, center, S(27), lit ? new Scalar(35, 136, 248) : new Scalar(20, 85, 153), -1);
            Cv2.Circle(frame, center, S(11), new Scalar(213, 236, 248), -1);
            void Box(int left, int top, int width, int height, int shade = 55) =>
                Cv2.Rectangle(frame, new Rect(x + S(left), y + S(top), S(width), S(height)), Scalar.All(shade), -1);
            if (key != '-') Box(-15, -13, 30, 26, 249);
            if (key is 'T' or 'E') Box(-6, -7, 12, 3);
            if (key == 'T') Box(-2, -7, 4, 15);
            if (key == 'E')
            {
                Box(-6, -7, 3, 15);
                Box(-6, -1, 11, 3);
                Box(-6, 5, 12, 3);
            }
            return frame;
        }

        foreach (var (dx, dy, scale) in new[] { (0, 0, 1d), (17, -3, .9), (-14, 3, 1.1), (9, 3, .8) })
        {
            using var image = Render(dx, dy, scale);
            foreach (var width in new[] { 960, 1280, 1600, 1920, 2560, 3840 })
            {
                using var raw = new Mat();
                using var frame = new Mat();
                Cv2.Resize(image, raw, new Size(width, width * 9 / 16), interpolation: InterpolationFlags.Area);
                Cv2.Resize(raw, frame, image.Size(), interpolation:
                    width > 1920 ? InterpolationFlags.Area : InterpolationFlags.Linear);
                if (SeatVision.ReadTransformKey(raw) != SeatVision.TransformKey.Active ||
                    SeatVision.ReadTransformKey(frame) != SeatVision.TransformKey.Active)
                    throw new InvalidDataException($"T 提示未通过分辨率与位置复核 {width} {scale} {dx} {dy}");
            }
        }
        foreach (var key in new[] { 'T', ' ', 'E', '-' })
        {
            using var disabled = Render(key: key, lit: key != 'T');
            if (SeatVision.ReadTransformKey(disabled) != (key == 'T' ? SeatVision.TransformKey.Inactive : SeatVision.TransformKey.Missing))
                throw new InvalidDataException($"错误放行不可用的 T 键或非 T 键 {key}");
        }
        using var unrelated = Render(dx: 50);
        using var cropped = new Mat(unrelated, new Rect(0, 0, 1600, 1080));
        if (SeatVision.ReadTransformKey(unrelated) != SeatVision.TransformKey.Missing ||
            SeatVision.ReadTransformKey(cropped) != SeatVision.TransformKey.Missing)
            throw new InvalidDataException("不支持的画幅或超出技能栏的提示被放行。");

        var origin = new WorldPoint(13979.16, 470.81);
        var path = new WorldPoint(13980.28, 468.64);
        var far = new WorldPoint(13982.29, 463.10);
        if (!TransformOrigin(origin, null, origin) || !TransformOrigin(origin, path, path) ||
            TransformOrigin(origin, null, path) || TransformOrigin(origin, path, far) ||
            TransformOrigin(origin, far, far))
            throw new InvalidDataException("前一段松键后的稳定点判断错误。");
        var prompt = new TransformPrompt(path, 1000);
        bool Accept(long time, bool active = true, SeatMotion motion = SeatMotion.Normal) =>
            prompt.Confirm(path, active, motion, time, time + 10);
        if (Accept(990) || Accept(1100) || Accept(1400) || !Accept(1510) ||
            Accept(1710, false) || Accept(1810) || !Accept(1910) || Accept(1910) ||
            Accept(2000, motion: SeatMotion.Flying) || Accept(2100) || Accept(2200, motion: SeatMotion.Climbing) ||
            prompt.Confirm(null, true, SeatMotion.Normal, 2300, 2320) || Accept(2400) ||
            prompt.Confirm(path, true, SeatMotion.Normal, 2500, 2800) || Accept(2900) ||
            prompt.Confirm(origin, true, SeatMotion.Normal, 3000, 3020) || Accept(3100) ||
            Accept(3800) || !Accept(3900) || !Accept(4100))
            throw new InvalidDataException("T 提示转向等待、连续帧或位置核验错误。");
        Console.WriteLine("Transform: 24 HUD scale/offset/resolution pairs, unavailable keys, coast and fresh T checks passed.");
    }
}
