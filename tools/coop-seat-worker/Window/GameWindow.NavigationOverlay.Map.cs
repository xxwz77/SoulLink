using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class GameWindow
{
    internal sealed partial class NavigationOverlay
    {
        // A pre-rendered, north-up projection. No world queries or Z assignment in the renderer.
        internal sealed record Backdrop(byte[] Png, double West, double North, double PixelsPerMeter, WorldPoint[][] Guide, FollowView? Follow = null,
            RouteSurfaceReview? Review = null);
        private sealed record Segment(WorldPoint A, WorldPoint B);
        private sealed record Tracker(int Node, WorldPoint Goal, WorldPoint[] Plan, Backdrop? Surface,
            WorldPoint? Here, double? Heading, long At, bool Live, Segment[] Trail, double? SurfaceZ = null)
        {
            internal bool Fresh(long now) => now >= At && now - At < 650;
        }

        private Tracker? _tracker;
        internal void SelectPoint(SeatWaypoint[] nodes, int index, IReadOnlyDictionary<int, Backdrop>? maps)
        {
            lock (_gate)
            {
                if (_stop) return;
                var node = nodes[index];
                if (node.Type == "teleport" || _tracker == null)
                {
                    var plan = nodes.Skip(index + 1).TakeWhile(n => n.Type != "teleport")
                        .Where(n => n.Type != "orientation").Select(n => n.Point).ToArray();
                    _tracker = new(node.Id, node.Point, plan, maps?.GetValueOrDefault(node.Id), null, null, 0, false, []);
                }
                else _tracker = _tracker with { Node = node.Id, Goal = node.Point, SurfaceZ = null };
                _wake.Set();
            }
        }

        private void EndObservation()
        {
            lock (_gate)
            {
                if (_stop || _tracker is not { Live: true } t) return;
                _tracker = t with { Live = false, Heading = null };
                _wake.Set();
            }
        }

        internal void Measure(WorldPoint fix, long at, double? heading, double? surfaceZ = null)
        {
            lock (_gate)
            {
                if (_stop || _tracker is not { } t || at < t.At || !double.IsFinite(fix.X) || !double.IsFinite(fix.Y)) return;
                if (t.Live && at - t.At < 80) return;
                var trail = t.Trail;
                if (t.Live && t.Here is { } p && at - t.At <= 400 && p.DistanceTo(fix) is > .025 and < 5)
                    trail = [.. trail.TakeLast(239), new(p, fix)];
                _tracker = t with { Here = fix, Heading = heading, At = at, Live = true, Trail = trail, SurfaceZ = surfaceZ };
                _wake.Set();
            }
        }

        private sealed partial class Canvas
        {
            private static readonly Rect MapPanel = new(24, 626, 400, 300);
            private Mat? _backdrop;
            private Backdrop? _source;
            private static readonly Scalar Mint = new(206, 238, 75, 255);
            private static readonly Scalar Gold = new(81, 224, 255, 255);
            private static readonly Scalar Violet = new(254, 145, 232, 255);
            private static readonly Scalar Ink = new(36, 25, 14, 255);

            private unsafe void DrawMap(Mat pixels, Tracker t)
            {
                var origin = Local(MapPanel.TopLeft);
                using var panel = new Mat(pixels, new Rect(origin, new Size(Scale(400), Scale(300))));
                panel.SetTo(Ink);
                using var area = new Mat(panel, new Rect(0, Scale(35), Scale(400), Scale(229)));
                area.SetTo(new Scalar(59, 44, 32, 255));
                var center = t.Here ?? t.Goal;
                double unit = 8 * _scale;
                Point Project(WorldPoint p) => new((int)Math.Round(area.Width * .5 + (center.X - p.X) * unit),
                    (int)Math.Round(area.Height * .5 + (center.Y - p.Y) * unit));
                if (_source != t.Surface || _backdrop == null)
                {
                    _backdrop?.Dispose();
                    _source = t.Surface;
                    _backdrop = _source == null ? null : Cv2.ImDecode(_source.Png, ImreadModes.Unchanged);
                }
                if (_backdrop != null && !_backdrop.Empty() && _source != null)
                {
                    using var transform = new Mat(2, 3, MatType.CV_64FC1, Scalar.All(0));
                    double factor = unit / _source.PixelsPerMeter;
                    transform.Set(0, 0, factor);
                    transform.Set(1, 1, factor);
                    transform.Set(0, 2, area.Width * .5 - (_source.West - center.X) * unit);
                    transform.Set(1, 2, area.Height * .5 - (_source.North - center.Y) * unit);
                    Cv2.WarpAffine(_backdrop, area, transform, area.Size(), InterpolationFlags.Linear, BorderTypes.Transparent);
                }
                else
                {
                    for (int i = 1; i < 10; i++)
                        Cv2.Line(area, new(Scale(i * 40), 0), new(Scale(i * 40), area.Height), new(72, 58, 41, 255));
                    for (int i = 1; i < 6; i++)
                        Cv2.Line(area, new(0, Scale(i * 40)), new(area.Width, Scale(i * 40)), new(72, 58, 41, 255));
                }
                foreach (var line in t.Surface?.Guide ?? [t.Plan])
                {
                    if (line.Length < 2) continue;
                    Point[][] points = [Array.ConvertAll(line, Project)];
                    Cv2.Polylines(area, points, false, Ink, Stroke(5), LineTypes.AntiAlias);
                    Cv2.Polylines(area, points, false, Mint, Stroke(2), LineTypes.AntiAlias);
                }
                foreach (var segment in t.Trail)
                    Cv2.Line(area, Project(segment.A), Project(segment.B), Violet, Stroke(3), LineTypes.AntiAlias);
                if (t.Surface?.Follow is { } follow)
                    foreach (var light in follow.Lights)
                    {
                        var at = Project(new(light.Base.X, light.Base.Y));
                        var color = light.Surveyed ? new Scalar(62, 107, 255, 255) : new Scalar(79, 185, 245, 255);
                        Cv2.Circle(area, at, Stroke(8), Ink, -1, LineTypes.AntiAlias);
                        Cv2.Circle(area, at, Stroke(6), color, light.Surveyed ? -1 : Stroke(2), LineTypes.AntiAlias);
                        Cv2.Line(area, at + new Point(0, Stroke(8)), at + new Point(0, Stroke(13)), color, Stroke(3));
                    }
                var dest = Project(t.Goal);
                var here = Project(center);
                double f = Math.Max(1, Math.Max(Math.Abs(dest.X - here.X) / (area.Width * .46),
                    Math.Abs(dest.Y - here.Y) / (area.Height * .43)));
                var target = new Point(here.X + (dest.X - here.X) / f, here.Y + (dest.Y - here.Y) / f);
                Cv2.Circle(area, target, Stroke(7), Ink, Stroke(6), LineTypes.AntiAlias);
                Cv2.Circle(area, target, Stroke(7), Gold, Stroke(3), LineTypes.AntiAlias);
                if (t.Here != null)
                {
                    Cv2.Circle(area, here, Stroke(9), Ink, -1, LineTypes.AntiAlias);
                    Cv2.Circle(area, here, Stroke(6), Mint, t.Live ? -1 : Stroke(2), LineTypes.AntiAlias);
                    if (t.Heading is double heading && t.Live)
                    {
                        double a = heading * Math.PI / 180;
                        Cv2.Line(area, here, new Point(here.X + Stroke(16) * Math.Cos(a), here.Y + Stroke(16) * Math.Sin(a)),
                            Mint, Stroke(3), LineTypes.AntiAlias);
                    }
                }
                nint old = SelectObject(_dc, Font(Stroke(17)));
                try
                {
                    void Label(string text, int x, int y, uint rgb)
                    {
                        var r = new NativeRect { Left = origin.X + Scale(x), Right = origin.X + Scale(395),
                            Top = origin.Y + Scale(y), Bottom = origin.Y + Scale(y + 30) };
                        SetTextColor(_dc, rgb);
                        DrawTextW(_dc, text, -1, ref r, 0x8824);
                    }
                    Label((_source != null ? "3D 导航" : "路线") + $"  #{t.Node}", 10, 2, 0xfff8ea);
                    Label(t.Here == null ? "等待落点" : !t.Live ? "上次定位" : t.SurfaceZ is double z ? $"图算Z {z:F2}" : "平面定位", 131, 2, 0x8fffff);
                    if (t.Here != null) Label($"平距 {center.DistanceTo(t.Goal):F1} 米", 247, 2, 0x8aefff);
                    Label("北↑", 360, 2, 0xffffff);
                    Label(t.Live ? "当前位置" : t.Here == null ? "待定位" : "上次位置", 31, 267, 0xffffff);
                    Label("目标", 148, 267, 0xffffff);
                    Label("实走", 228, 267, 0xffffff);
                    Label(_source != null ? "试算计划" : "原节点", 309, 267, 0xffffff);
                }
                finally { if (old != 0) SelectObject(_dc, old); GdiFlush(); }
                Cv2.Circle(panel, new(17 * _scale, Scale(282)), Stroke(5), Mint, -1);
                Cv2.Circle(panel, new(135 * _scale, Scale(282)), Stroke(5), Gold, Stroke(3));
                Cv2.Line(panel, new(Scale(204), Scale(282)), new(Scale(222), Scale(282)), Violet, Stroke(4));
                Cv2.Line(panel, new(Scale(285), Scale(282)), new(Scale(303), Scale(282)), Mint, Stroke(3));
                for (int y = 0; y < panel.Height; y++)
                    foreach (ref var v in new Span<Vec4b>((void*)panel.Ptr(y), panel.Width)) v.Item3 = 255;
            }
        }

        private static void VerifyPanels()
        {
            var demo = new Tracker(2, new(4, 5), [new(2, 3), new(4, 5)], null, new(2, 3), 15, 1000, true, []);
            if (!demo.Fresh(1649) || demo.Fresh(1650)) throw new InvalidDataException("定位时效错误");
            using var canvas = new Canvas();
            var frame = new Frame([], 0, 0, [], [], 0, Status: new("路线", ["准备", "传送", "移动"], "采样"), Map: demo);
            foreach (int width in new[] { 480, 1280, 1920, 2560 })
                if (!canvas.Paint(frame, width, width * 9 / 16)) throw new InvalidDataException("导航面板缺失");
        }
    }
}
