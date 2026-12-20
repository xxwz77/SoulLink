using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SceneObstacles
{
    internal static void Verify()
    {
        using var detector = new SceneObstacles();
        using var first = TestFrame(0);
        using var second = TestFrame(1);
        using var third = TestFrame(2);
        if (detector.Observe(first, [], 0).Length != 0 || detector.Observe(second, [], 100).Length != 0)
            throw new InvalidDataException("孤立轮廓或一次位移不能确认近景障碍。");
        var found = detector.Observe(third, [], 200);
        if (found.Length != 1 || found[0] is not { OnPath: true, Support: >= 4,
            Parallax: > 2 and < 4, Confidence: > .65 and <= 1, Coverage: > .12 and < .26,
            LeftGap: >= 0 and < .1, RightGap: > .7 and <= 1 } ||
            found[0].Contour.Length < 6 || found[0].Bounds.Top is < 570 or > 590 ||
            found[0].Bounds.Bottom is < 745 or > 765 ||
            Cv2.ContourArea(found[0].Contour) >= Area(found[0].Bounds) * .96)
            throw new InvalidDataException("近景阶形物体的轮廓、接地位置或占路比例错误。");

        // Same image, new guide. Recompute coverage, preserving the visible silhouette.
        var aside = detector.Observe(third, [new(960, 805), new(1230, 720)], 300);
        if (aside.Length != 1 || aside[0].OnPath || aside[0].RightGap != 1 ||
            !aside[0].Contour.SequenceEqual(found[0].Contour) ||
            detector.Observe(third, [], 560).Length != 0)
            throw new InvalidDataException("改道后仍沿用原占路比例或冻结画面保留了旧预警。");
        detector.Reset();
        if (detector.Observe(first, [], 600).Length != 0 || detector.Observe(second, [], 700).Length != 0 ||
            detector.Observe(third, [], 1300).Length != 0)
            throw new InvalidDataException("不连续的观测不应继承障碍证据。");

        Reject("一致平移的地面纹理", i => TestFrame(i, dx: 1));
        Reject("缺少相机运动的局部特效", i => TestFrame(i, bg: 0));
        Reject("运动背景上的静止图标", i => TestFrame(i, dx: 0));
        Reject("横向地砖缝", i => TestFrame(i, slab: true));
        Reject("远处物体", i => TestFrame(i, y: 68));
        Reject("角色", i => TestFrame(i, x: 175));
        Reject("瞄准时的左侧角色", i =>
        {
            var frame = TestFrame(i);
            Cv2.Circle(frame, new Point(960, 540), 4, Scalar.White, -1);
            return frame;
        });
        Reject("右侧队伍栏", i => TestFrame(i, x: 325));

        void Reject(string scenario, Func<int, Mat> image)
        {
            detector.Reset();
            for (int i = 0; i < 3; i++)
            {
                using var frame = image(i);
                if (detector.Observe(frame, [], 100 * i).Length != 0)
                    throw new InvalidDataException(scenario + "被误判成近景障碍。");
            }
        }
    }

    // A known stepped face on a textured translating plane. The test goes
    // through the real frame reducer, contour finder and forward/backward LK.
    private static Mat TestFrame(int i, int dx = 4, int bg = 1, int x = 124, int y = 116, bool slab = false)
    {
        using var tiny = new Mat(216, 384, MatType.CV_8UC3, Scalar.All(88));
        var random = new Random(81);
        for (int j = 0; j < 1500; j++)
        {
            var p = new Point(random.Next(384) + bg * i, random.Next(216));
            Cv2.Circle(tiny, p, 1, Scalar.All(random.Next(2) == 0 ? 68 : 108), -1);
        }
        x += i * dx;
        if (slab)
            Cv2.Line(tiny, new(0, y), new(383, y), Scalar.All(180), 3);
        else
        {
            Point[] face = [new(x,y), new(x+14,y), new(x+14,y+10), new(x+23,y+10),
                new(x+23,y+35), new(x+4,y+35), new(x,y+31)];
            Cv2.FillPoly(tiny, [face], Scalar.All(185));
            for (int k = 0; k < 16; k++)
                Cv2.Circle(tiny, new Point(x + random.Next(3, 12), y + random.Next(4, 31)), 1, Scalar.All(156), -1);
        }
        var frame = new Mat();
        Cv2.Resize(tiny, frame, new Size(1920,1080), interpolation:InterpolationFlags.Nearest);
        return frame;
    }
}
