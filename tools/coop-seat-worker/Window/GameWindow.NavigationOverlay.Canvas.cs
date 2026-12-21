using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class GameWindow
{
    internal sealed partial class NavigationOverlay
    {
        private sealed partial class Canvas : IDisposable
        {
            private nint _dc, _bitmap, _old, _pixels;
            private readonly Dictionary<int, nint> _fonts = [];
            private int _width, _height;
            private Rect _dirty;
            private double _scale;
            private int Scale(double n) => (int)Math.Round(n * _scale);
            private int Stroke(double n) => Math.Max(1, Scale(n));
            private Point Local(Point p) => new(Scale(p.X) - _dirty.X, Scale(p.Y) - _dirty.Y);
            internal bool HasPath { get; private set; }

            public void Dispose()
            {
                _backdrop?.Dispose();
                _backdrop = null;
                if (_old != 0) SelectObject(_dc, _old);
                if (_bitmap != 0) DeleteObject(_bitmap);
                foreach (var font in _fonts.Values) DeleteObject(font);
                _fonts.Clear();
                if (_dc != 0) DeleteDC(_dc);
                _dc = _bitmap = _old = _pixels = 0;
                _width = _height = 0;
            }

            // Retain a high-water DIB so movement of a contour does not cause
            // per-frame GDI allocations. Only the requested rectangle is used.
            private void Reserve()
            {
                if (_dirty.Width <= _width && _dirty.Height <= _height) return;
                int w = Math.Max(_width, (_dirty.Width + 127) & ~127);
                int h = Math.Max(_height, (_dirty.Height + 127) & ~127);
                Dispose();
                _dc = CreateCompatibleDC(0);
                if (_dc == 0) throw new InvalidOperationException();
                _bitmap = CreateDIBSection(_dc, [40, w, -h, 0x200001, 0, 0, 0, 0, 0, 0], 0, out _pixels, 0, 0);
                if (_bitmap == 0 || _pixels == 0) throw new InvalidOperationException();
                _old = SelectObject(_dc, _bitmap);
                if (_old == 0) throw new InvalidOperationException();
                _width = w;
                _height = h;
                SetBkMode(_dc, 1);
            }

            private Mat Surface() => Mat.FromPixelData(_dirty.Height, _dirty.Width, MatType.CV_8UC4, _pixels, 4L * _width);

            internal bool Publish(nint hwnd, NativePoint origin)
            {
                origin.X += _dirty.X;
                origin.Y += _dirty.Y;
                NativePoint size = new() { X = _dirty.Width, Y = _dirty.Height }, zero = default;
                int blend = 0x01ff0000;
                return UpdateLayeredWindow(hwnd, 0, ref origin, ref size, _dc, ref zero, 0, ref blend, 2);
            }

            internal Mat Snapshot()
            {
                var image = new Mat(Height, Width, MatType.CV_8UC4, Scalar.All(0));
                if (_dirty.Width > 0)
                {
                    using var region = new Mat(image, _dirty);
                    using var pixels = Surface();
                    pixels.CopyTo(region);
                }
                return image;
            }

            internal void ResetLayout()
            {
                _labels.Clear();
                _prior.Clear();
                _dirty = default;
                HasPath = false;
            }

            // The HWND extent and the DIB capacity are independent. Leave
            // movement room, slide only at an edge and grow in whole blocks.
            // A one-pixel box change must not resize the layered window.
            private static (int Start, int Size) Fit(int pos, int length, int old, int size, int limit)
            {
                if (size < length) size = (length + 96 + 127) & ~127;
                size = Math.Min(size, limit);
                if (old > pos || old + size < pos + length || old + size > limit)
                    old = Math.Clamp(pos - (size - length) / 2, 0, limit - size);
                return (old, size);
            }

            private static double Depth(Frame view, Rect box) =>
                Math.Clamp(1 + (box.Bottom - view.FeetY) / (double)Math.Max(1, view.SpanPixels), .25, 1.12);

            internal bool Paint(Frame view, int width, int height)
            {
                _scale = width / (double)Width;
                var line = VisibleLine(view);
                Layout(view, line);
                Rect content = default;
                HasPath = false;
                void Include(Rect box) => content = content.Width == 0 ? box : content | box;
                if (line.Length > 1) Include(Cv2.BoundingRect(line));
                foreach (var obstacle in view.Obstacles)
                    if (obstacle.Contour.Length >= 3) Include(obstacle.Bounds);
                foreach (var label in _labels) Include(label.Materials == null && label.Hint == null ? label.Box : label.Box | label.Source);
                if (view.Status != null) Include(StatusPanel);
                if (view.Map != null) Include(MapPanel);
                if (view.Map?.Surface?.Follow != null) Include(FollowPanel);
                if (content.Width == 0) { ResetLayout(); return false; }
                const int margin = 20;
                var scaled = new Rect(Scale(content.X - margin), Scale(content.Y - margin),
                    Scale(content.Width + 2 * margin), Scale(content.Height + 2 * margin)) & new Rect(0, 0, width, height);
                if (scaled.Width <= 0 || scaled.Height <= 0) { ResetLayout(); return false; }
                var (x, w) = Fit(scaled.X, scaled.Width, _dirty.X, _dirty.Width, width);
                var (y, h) = Fit(scaled.Y, scaled.Height, _dirty.Y, _dirty.Height, height);
                _dirty = new Rect(x, y, w, h);
                Reserve();
                using var pixels = Surface();
                pixels.SetTo(Scalar.All(0));
                if (line.Length > 1) Ground(pixels, line, view);
                // A closer silhouette erases both the route and any farther
                // outline behind its actual face, not its bounding rectangle.
                var faces = view.Obstacles;
                if (faces.Length > 1) faces = faces.OrderBy(o => o.Bounds.Bottom).ToArray();
                foreach (var obstacle in faces)
                {
                    if (obstacle.Contour.Length < 3) continue;
                    double depth = Depth(view, obstacle.Bounds);
                    Point[][] outline = [Array.ConvertAll(obstacle.Contour, Local)];
                    Cv2.FillPoly(pixels, outline, Scalar.All(0));
                    Cv2.Polylines(pixels, outline, true, new Scalar(8, 22, 36, 98 + 77 * depth),
                        Stroke(1.7 + 2.65 * depth), LineTypes.AntiAlias);
                    double alpha = 142 + 94 * depth;
                    Cv2.Polylines(pixels, outline, true, new Scalar(.22 * alpha, .84 * alpha, alpha, alpha),
                        Stroke(.48 + 1.65 * depth), LineTypes.AntiAlias);
                }
                DrawLabels(pixels);
                if (view.Status != null) DrawStatus(pixels, view.Status);
                if (view.Map != null) DrawMap(pixels, view.Map);
                if (view.Map?.Surface?.Follow is { } follow) DrawFollow(pixels, view.Map, follow);
                return view.Status != null || view.Map != null || HasPath || faces.Any(o => o.Contour.Length >= 3) || _labels.Count != 0;
            }

            private static readonly Rect StatusPanel=new(24,265,400,167);
            private unsafe void DrawStatus(Mat pixels,RunStatus status)
            {
                var p=Local(StatusPanel.TopLeft);
                var box=new Rect(p,new Size(Scale(StatusPanel.Width),Scale(StatusPanel.Height)));
                using var panel=new Mat(pixels,box);
                panel.SetTo(new Scalar(36,25,14,213));
                Cv2.Rectangle(panel,new Rect(0,0,Stroke(4),panel.Height),new Scalar(201,226,40,255),-1);
                nint old=SelectObject(_dc,Font(Stroke(17)));
                try
                {
                    void Row(string text,int y,uint ink)
                    {
                        var r=new NativeRect { Left=p.X+Scale(14),Right=p.X+Scale(389),
                            Top=p.Y+Scale(y),Bottom=p.Y+Scale(y+25) };
                        SetTextColor(_dc,ink);
                        DrawTextW(_dc,text,-1,ref r,0x8824);
                    }
                    Row(status.Title,5,0xfff8ea);
                    Row(status.Metrics,31,0xabea63);
                    Row(status.Gpu,57,0xabea63);
                    for(int i=0;i<status.Rows.Length;i++)
                        Row(status.Rows[i],84+i*26,i==status.Rows.Length-1 ? 0xffffffu : 0xd9c8b5u);
                }
                finally { if(old!=0) SelectObject(_dc,old); GdiFlush(); }
                for(int y=0;y<panel.Height;y++)
                    foreach(ref var v in new Span<Vec4b>((void*)panel.Ptr(y),panel.Width))
                        v.Item3=Math.Max(v.Item3,Math.Max((byte)213,Math.Max(v.Item0,Math.Max(v.Item1,v.Item2))));
            }

            internal static void VerifyMotion()
            {
                using var canvas = new Canvas();
                static Frame Moving(int i)
                {
                    int size = 80 + 2 * i, x = 1120 + 4 * i, y = 520 + 8 * i;
                    Point[] border = [new(x, y), new(x + size, y), new(x + size, y + size), new(x, y + size)];
                    var obstacle = new SceneObstacle(border, Cv2.BoundingRect(border), .5, .2, .3, .95);
                    // A temporary gauge blocks the preferred side, then clears.
                    SceneEntity[] bars = i == 0 ? [new("未知怪物", new(x, y - 25, size, 8), true, .72)] : [];
                    return new Frame([], 804, 488, [obstacle], bars, 100 + i * 40);
                }
                var first = Moving(0);
                if (!canvas.Paint(first, Width, Height) || canvas._labels.Single().Side != Anchor.Left ||
                    !first.SameScene(Moving(0) with { At = 140 }) || first.SameScene(Moving(1)) ||
                    !first.Fresh(449) || first.Fresh(450))
                    throw new InvalidDataException("覆盖层初次定位或帧时效错误。");
                var bitmap = canvas._bitmap;
                var extent = canvas._dirty.Size;
                int initial = canvas._labels[0].Size;
                for (int i = 1; i <= 22; i++)
                {
                    var frame = Moving(i);
                    if (!canvas.Paint(frame, Width, Height) || canvas._bitmap != bitmap || canvas._dirty.Size != extent ||
                        canvas._labels.Single().Side != Anchor.Left ||
                        canvas._labels[0].Box.Right != frame.Obstacles[0].Bounds.Left - 9)
                        throw new InvalidDataException("平移缩放时覆盖层重建或标签跳位。");
                    using var pixels = canvas.Surface();
                    var p = canvas.Local(frame.Obstacles[0].Contour[0]);
                    if (pixels.At<Vec4b>(p.Y, p.X).Item3 == 0) throw new InvalidDataException("移动轮廓丢失。");
                }
                if (canvas._labels[0].Size <= initial ||
                    canvas.Paint(new([], 804, 488, [], [], 1020), Width, Height) || canvas._labels.Count != 0 ||
                    !canvas.Paint(Moving(2) with { At = 1060 }, Width, Height) || canvas._labels[0].Side != Anchor.Above)
                    throw new InvalidDataException("远近缩放或空帧清除错误。");

                static SceneEntity Ore(int x, int y) => new("克什尼克晶矿", new(x - 23, y - 24, 46, 48), false, .98)
                    { Identified = true };
                var ores = new Frame([], 804, 488, [], [Ore(160, 295), Ore(224, 278), Ore(310, 324)], 1100);
                if (!canvas.Paint(ores, Width, Height) || canvas._labels.Single().Caption != "克什尼克晶矿 ×3" ||
                    (canvas._labels[0].Box & SeatVision.MiniMap).Width > 0)
                    throw new InvalidDataException("左侧同名矿物在首帧未正确聚合。");
                using var image = canvas.Snapshot();
                foreach (var ore in ores.Entities)
                    if (image.At<Vec4b>(ore.Bounds.Top + 24, ore.Bounds.Left + 23).Item3 == 0)
                        throw new InvalidDataException("矿物引线没有连接当前识别点。");

                var split = ores with
                {
                    Entities = [ores.Entities[0] with { Role = SceneRole.Current },
                        ores.Entities[1] with { Role = SceneRole.Next }, ores.Entities[2]]
                };
                if (ores.SameScene(split) || !canvas.Paint(split, Width, Height) || canvas._labels.Count != 3 ||
                    canvas._labels.Any(label => label.Materials?.Count != 1) ||
                    canvas._labels.Select(label => label.Role).Distinct().Count() != 3)
                    throw new InvalidDataException("不同执行状态的同名矿物被合并。");
                using var roles = canvas.Snapshot();
                var active = roles.At<Vec4b>(295, 160);
                var future = roles.At<Vec4b>(278, 224);
                var visible = roles.At<Vec4b>(324, 310);
                if (active.Item1 <= active.Item0 || future.Item1 >= active.Item1 / 2 || visible.Item0 <= visible.Item1)
                    throw new InvalidDataException("当前、下一处和普通矿物的实心、空心或配色错误。");

                // With no observations only the route's separate hollow cue
                // remains. It must move, resize and vanish with that input.
                var route = new Frame([], 804, 488, [], [], 1140, new("甜甜花", 875, 472, 90, 0));
                if (!canvas.Paint(route, Width, Height) || canvas._labels.Single().Kind != Kind.Upcoming ||
                    canvas._labels[0].Box.Top <= 472 || canvas._labels[0].Materials != null)
                    throw new InvalidDataException("空场景预告未单独显示。");
                int far = canvas._labels[0].Size;
                var near = route with { At = 1180, Upcoming = new("甜甜花", 899, 490, 12, 0) };
                if (route.SameScene(near) || !canvas.Paint(near, Width, Height) ||
                    canvas._labels.Single().Size <= far || !canvas._labels[0].Source.Contains(new Point(899, 490)))
                    throw new InvalidDataException("预告未随距离和投影更新。");
                foreach (int side in new[] { -1, 1 })
                {
                    var edge = route with { Upcoming = new("甜甜花", 960 + side * 900, 646, 96, side) };
                    if (!canvas.Paint(edge, Width, Height) || canvas._labels.Count != 1)
                        throw new InvalidDataException("边缘方向预告丢失。");
                    using var pixels = canvas.Surface();
                    var tip = canvas.Local(new Point(960 + side * 905, 646));
                    var tail = canvas.Local(new Point(960 + side * 895, 646));
                    if (pixels.At<Vec4b>(tip.Y, tip.X).Item0 <= pixels.At<Vec4b>(tail.Y, tail.X).Item0)
                        throw new InvalidDataException("边缘箭头方向错误。");
                }
                // The two coordinates can coincide at the same screen edge.
                var paired = route with
                {
                    Upcoming = new("甜甜花", 60, 330, 96, -1),
                    Current = new("克什尼克晶矿", 60, 330, 18, -1, SceneRole.Current)
                };
                if (!canvas.Paint(paired, Width, Height) || canvas._labels.Count != 2 ||
                    canvas._labels[0].Role != SceneRole.Current || canvas._labels[1].Role != SceneRole.Next ||
                    (canvas._labels[0].Box & canvas._labels[1].Box).Width > 0 ||
                    (canvas._labels[0].Source & canvas._labels[1].Source).Width > 0 ||
                    (canvas._labels[0].Box & canvas._labels[1].Source).Width > 0 ||
                    (canvas._labels[1].Box & canvas._labels[0].Source).Width > 0)
                    throw new InvalidDataException("同侧当前与下一处预告未错开。");
                var single = paired with { Upcoming = null };
                if (single.SameScene(paired) || !canvas.Paint(single, Width, Height) ||
                    canvas._labels.Single().Role != SceneRole.Current)
                    throw new InvalidDataException("仅有当前预告的空帧显示异常。");
                if (canvas.Paint(route with { Upcoming = null }, Width, Height))
                    throw new InvalidDataException("路线切换后旧预告残留。");
            }

            // A centreline can cross a concave face even when neither endpoint
            // is inside. Stop at the first crossing and never rejoin behind it.
            private static Point[] VisibleLine(Frame view)
            {
                var line = view.Line;
                if (line.Length < 2 || view.Obstacles.Length == 0) return line;
                static double Cross(Point a, Point b) => (double)a.X * b.Y - (double)a.Y * b.X;
                foreach (var obstacle in view.Obstacles)
                    if (obstacle.Bounds.Contains(line[0]) && obstacle.Contour.Length >= 3 &&
                        Cv2.PointPolygonTest(obstacle.Contour, new Point2f(line[0].X, line[0].Y), false) >= 0)
                        return [];

                for (int i = 1; i < line.Length; i++)
                {
                    var a = line[i - 1];
                    var b = line[i];
                    var step = b - a;
                    double cut = double.PositiveInfinity;
                    foreach (var obstacle in view.Obstacles)
                    {
                        var box = obstacle.Bounds;
                        if (obstacle.Contour.Length < 3 || Math.Max(a.X, b.X) < box.Left || Math.Min(a.X, b.X) >= box.Right ||
                            Math.Max(a.Y, b.Y) < box.Top || Math.Min(a.Y, b.Y) >= box.Bottom) continue;
                        var start = obstacle.Contour[^1];
                        foreach (var end in obstacle.Contour)
                        {
                            var edge = end - start;
                            double area = Cross(step, edge);
                            if (area != 0)
                            {
                                double t = Cross(start - a, edge) / area, u = Cross(start - a, step) / area;
                                if (t is >= 0 and <= 1 && u is >= 0 and <= 1) cut = Math.Min(cut, t);
                            }
                            start = end;
                        }
                    }
                    if (cut <= 1)
                    {
                        var prefix = line[..(i + 1)];
                        prefix[i] = new(a.X + (int)Math.Round(cut * step.X), a.Y + (int)Math.Round(cut * step.Y));
                        return prefix;
                    }
                }
                return line;
            }

            private void Ground(Mat pixels, Point[] line, Frame view)
            {
                double Depth(double y) => Math.Clamp(1 - (view.FeetY - y) / Math.Max(1, view.SpanPixels), .22, 1);
                var points = Array.ConvertAll(line, Local);
                // Draw each pass across the whole stroke, avoiding dark seams at
                // the short projected segments. Colours are premultiplied BGRA.
                for (int layer = 0; layer < 3; layer++)
                for (int i = 1; i < points.Length; i++)
                {
                    double depth = Depth((line[i].Y + line[i - 1].Y) * .5);
                    double alpha = 108 + 101 * depth;
                    var (ink, width) = layer switch
                    {
                        0 => (new Scalar(25, 23, 2, 27), 6 + 16 * depth),
                        1 => (new Scalar(27, 17, 5, 96 + 63 * depth), 4 + 9 * depth),
                        _ => (new Scalar(alpha, alpha * (.74 + .23 * depth), alpha * (.06 + .16 * depth), alpha), 2 + 8 * depth)
                    };
                    Cv2.Line(pixels, points[i - 1], points[i], ink, Stroke(width), LineTypes.AntiAlias);
                }

                double next = 98;
                for (int i = 1; i < line.Length; i++)
                {
                    var a = line[i - 1];
                    var b = line[i];
                    double dx = b.X - a.X, dy = b.Y - a.Y, length = Math.Sqrt(dx * dx + dy * dy);
                    if (length < 1) continue;
                    while (next <= length)
                    {
                        double depth = Depth(a.Y + dy * next / length);
                        double r = 4 + 7 * depth;
                        Point At(double along, double side) => new(
                            Scale(a.X + (dx * along - dy * side) / length) - _dirty.X,
                            Scale(a.Y + (dy * along + dx * side) / length) - _dirty.Y);
                        var tip = At(next, 0);
                        var left = At(next - r, r);
                        var right = At(next - r, -r);
                        void Chevron(Scalar ink, int width)
                        {
                            Cv2.Line(pixels, left, tip, ink, width, LineTypes.AntiAlias);
                            Cv2.Line(pixels, right, tip, ink, width, LineTypes.AntiAlias);
                        }
                        Chevron(new Scalar(59, 43, 7, 164), Stroke(3 + 2 * depth));
                        Chevron(Scalar.All(246), Stroke(1.5 + 1.6 * depth));
                        next += 32 + 67 * depth;
                    }
                    next -= length;
                }

                // Leave an opening for the avatar even when its shoes straddle
                // the path. The mask affects only the ground layer.
                int feet = view.FeetY;
                const int shoe = 66, shoulder = 78;
                Point[] body = [Local(new(960 - shoe, feet + 18)), Local(new(960 - shoulder, feet - 224)),
                    Local(new(960 + shoulder, feet - 224)), Local(new(960 + shoe, feet + 18))];
                Cv2.FillConvexPoly(pixels, body, Scalar.All(0));
                HasPath = line.Any(p => p.Y < feet - 224 || Math.Abs(p.X - 960) >
                    shoe + (feet + 18 - p.Y) * (shoulder - shoe) / 242d);
            }
        }
    }
}
