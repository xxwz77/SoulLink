using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SceneTracking
{
    internal static void Verify()
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidDataException("场景追踪 · " + message);
        }

        using var tracker = new SceneTracking();
        using var frame = new Mat(Height, Width, MatType.CV_8UC3);
        var (face, tags) = Draw(frame, 0);
        Point[] original = [.. face.Contour];
        for (int i = 0; i <= 6; i++)
        {
            var (obstacle, entities) = i == 0 ? (face, tags) : Draw(frame, i);
            var jitter = obstacle.Contour.Reverse().Select(p => new Point(p.X + 4, p.Y - 3)).ToArray();
            var noisy = obstacle with { Contour = jitter, Bounds = Cv2.BoundingRect(jitter) };
            var show = tracker.Update(frame,
                i switch { 0 => [obstacle], 3 => [], 6 => [noisy], _ => null },
                i switch { 0 => entities, 3 => [], 6 => [.. entities.Reverse()], _ => null }, 50 * i);
            Check(show.Obstacles.Length == 1 && show.Obstacles[0].Contour.Length == original.Length,
                $"第 {i} 帧漏掉近景");
            var contour = show.Obstacles[0].Contour;
            Check(contour.Zip(obstacle.Contour).All(p => p.First.DistanceTo(p.Second) <= 4),
                $"第 {i} 帧缩放、旋转或重检抖动");
            Check(show.Entities.Length == 5 && show.Entities.All(e => e.Identified),
                $"第 {i} 帧明确实体丢失或多出猜测标签");
            for (int j = 0; j < 5; j++)
            {
                var r = show.Entities[j].Bounds;
                var g = entities[j].Bounds;
                Check(Math.Abs(r.X + r.Width / 2 - g.X - g.Width / 2) <= 3 &&
                    Math.Abs(r.Y + r.Height / 2 - g.Y - g.Height / 2) <= 3 &&
                    (!entities[j].IsUi || r == g), $"第 {i} 帧实体 {j} 错位");
            }
        }
        Check(face.Contour.SequenceEqual(original), "原始检测被改写");
        Background(frame, 7);
        var lost = tracker.Update(frame, null, null, 350);
        Check(lost.Obstacles.Length == 0 && lost.Entities.Length == 0, "遮挡后轮廓粘在背景");
        Draw(frame, 0);
        tracker.Update(frame, [face], tags, 400);
        frame.SetTo(Scalar.White);
        var cut = tracker.Update(frame, null, null, 450);
        Check(cut.Obstacles.Length == 0 && cut.Entities.Length == 0, "转场残留");
        Draw(frame, 0);
        tracker.Update(frame, [face], tags, 500);
        var held = tracker.Update(frame, [], [tags[3] with { Identified = false }], 625);
        Check(held.Obstacles.Length == 1 && held.Entities.All(e => e.Name != tags[3].Name),
            "相同画面丢轮廓或未知实体继承名称");
        Check(tracker.Update(frame, [], [], 750) is { Obstacles.Length: 0, Entities.Length: 0 },
            "连续漏检残留");
        tracker.Update(frame, [face], tags, 800);
        Check(tracker.Update(frame, null, null, 1100) is { Obstacles.Length: 0, Entities.Length: 0 },
            "不连续采样复用旧证据");
        tracker.Update(frame, [face], tags, 1150);
        tracker.Reset();
        Check(tracker.Update(frame, null, null, 1200) is { Obstacles.Length: 0, Entities.Length: 0 },
            "重置后仍有旧目标");

        tracker.Update(frame, [face], [], 1300);
        for (int i = 1; i <= 12; i++)
        {
            int d = (i % 2 == 0 ? 4 : -4);
            var points = original.Select(p => new Point(p.X + d, p.Y - d)).ToArray();
            var shifted = face with { Contour = points, Bounds = Cv2.BoundingRect(points) };
            var shown = tracker.Update(frame, [shifted], null, 1300 + 125 * i);
            Check(shown.Obstacles.Single().Contour.Zip(original).All(p => p.First.DistanceTo(p.Second) <= 2),
                "连续重检使静止轮廓的拐角向内缩进");
        }

        // Flat face and textured scenery move in opposite directions.
        tracker.Reset();
        for (int i = 0; i < 4; i++)
        {
            Background(frame, i);
            int x = 710 + i * 30;
            Point[] corners = [new(x, 520), new(x + 112, 520), new(x + 112, 664), new(x, 664)];
            var plate = face with { Contour = corners, Bounds = Cv2.BoundingRect(corners) };
            Cv2.FillPoly(frame, [corners], Scalar.All(91));
            var shown = tracker.Update(frame, i == 0 ? [plate] : null, [], i * 50);
            Check(shown.Obstacles.Length == 1 && Math.Abs(shown.Obstacles[0].Bounds.X - x) <= 2,
                "低对比轮廓随远景漂移");
        }

        tracker.Reset();
        frame.SetTo(Scalar.All(60));
        var left = tags[0] with { Bounds = new Rect(420, 400, 38, 42) };
        var right = left with { Bounds = new Rect(480, 400, 38, 42) };
        foreach (var tag in new[] { left, right })
        {
            Cv2.Rectangle(frame, tag.Bounds, Scalar.All(180), -1);
            Cv2.Circle(frame, tag.Bounds.TopLeft + new Point(12, 13), 9, Scalar.White, -1);
        }
        tracker.Update(frame, [], [left, right], 0);
        Cv2.Rectangle(frame, left.Bounds, Scalar.All(60), -1);
        Check(tracker.Update(frame, null, null, 50).Entities is [var survivor] && survivor.Bounds == right.Bounds,
            "消失的目标移到了相邻的同类物体上");
    }

    // Foreground moves against a translating textured plane. Several targets
    // share a name and sit near the left edge below the minimap.
    private static Random Background(Mat frame, int i)
    {
        frame.SetTo(Scalar.All(68));
        var random = new Random(193);
        for (int j = 0; j < 1400; j++)
        {
            var p = new Point(random.Next(Width + 100) - i * 9, random.Next(Height));
            Cv2.Circle(frame, p, 4, Scalar.All(random.Next(24, 127)), -1);
        }
        return random;
    }

    private static (SceneObstacle, SceneEntity[]) Draw(Mat frame, int i)
    {
        var random = Background(frame, i);
        double angle = .04 * i, scale = 1 + .034 * i;
        Point Map(int x, int y) => new((int)Math.Round(642 + 16 * i +
            scale * (x * Math.Cos(angle) - y * Math.Sin(angle))), (int)Math.Round(632 - 4 * i +
            scale * (x * Math.Sin(angle) + y * Math.Cos(angle))));
        Point[] shape = [Map(-67,-88), Map(24,-88), Map(24,-46), Map(67,-46),
            Map(67,88), Map(-50,88), Map(-67,70)];
        Cv2.FillPoly(frame, [shape], Scalar.All(174));
        for (int k = 0; k < 47; k++)
            Cv2.Circle(frame, Map(random.Next(-55, 54), random.Next(-34, 72)), 4, Scalar.All(random.Next(85, 236)), -1);
        var obstacle = new SceneObstacle(shape, Cv2.BoundingRect(shape), .3, .2, .5, .9);

        List<SceneEntity> labels = [];
        foreach (var p in new Point[] { new(160, 295), new(224, 278), new(310, 324) })
        {
            int x = p.X + 8 * i, y = p.Y + 2 * i;
            Point[] gem = [new(x-15,y+10), new(x-8,y-13), new(x+4,y-18), new(x+15,y+5), new(x,y+18)];
            Cv2.FillPoly(frame, [gem], new Scalar(197, 155, 219));
            Cv2.Line(frame, new(x-8,y-9), new(x+5,y+9), Scalar.White, 4);
            labels.Add(new("晶矿", Cv2.BoundingRect(gem), false, .96) { Identified = true });
        }
        var bar = new Rect(948 + 12 * i, 386 - 6 * i, 112, 5);
        Cv2.Rectangle(frame, bar, new Scalar(90, 92, 240), -1);
        labels.Add(new("水史莱姆", bar, true, .94) { Identified = true });
        var ui = new Rect(1220, 520, 76, 24);
        Cv2.Rectangle(frame, ui, Scalar.All(30), -1);
        for (int x = 1224; x < 1292; x += 18) Cv2.Rectangle(frame, new Rect(x, 523, 13, 17), Scalar.White, 2);
        labels.Add(new("薄荷", ui, false, .96) { Identified = true, IsUi = true });
        labels.Add(new("未知怪物", new Rect(717, 386, 80, 5), true, .72));
        return (obstacle, labels.ToArray());
    }
}
