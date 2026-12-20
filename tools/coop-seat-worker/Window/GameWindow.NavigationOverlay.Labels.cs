using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class GameWindow
{
    internal sealed partial class NavigationOverlay
    {
        private sealed partial class Canvas
        {
            private enum Kind { Obstacle, Monster, Material, Upcoming }
            private enum Anchor { Above, Left, Right, Below }
            private readonly record struct Label(string Text, Rect Box, Kind Kind, Rect Source, bool Ui, Anchor Side, int Size,
                List<Point>? Materials, ScenePreview? Hint, SceneRole Role, int Shift)
            {
                internal string Caption => Materials is { Count: > 1 } ? $"{Text} ×{Materials.Count}" : Text;
            }
            private List<Label> _labels = [], _prior = [];

            // Borrow only placement and type size. The sensor must supply a
            // current observation for every label, including after an occlusion.
            private Label? Match(string name, Kind kind, Rect box, bool ui, SceneRole role)
            {
                int best = -1, distance = ui ? 20 : 104;
                for (int i = 0; i < _prior.Count; i++)
                {
                    var old = _prior[i];
                    if (old.Kind != kind || old.Text != name || old.Ui != ui || old.Role != role) continue;
                    var r = old.Source;
                    int delta = Math.Abs(box.X + box.Width / 2 - r.X - r.Width / 2) +
                        Math.Abs(box.Bottom - r.Bottom) + Math.Abs(box.Width - r.Width) / 3;
                    if (delta >= distance) continue;
                    best = i;
                    distance = delta;
                }
                if (best < 0) return null;
                var match = _prior[best];
                _prior.RemoveAt(best);
                return match;
            }

            private void Layout(Frame view, Point[] line)
            {
                (_labels, _prior) = (_prior, _labels);
                _labels.Clear();
                static bool Hud(Rect r) => (r & SeatVision.MiniMap).Width > 0 ||
                    r.Left < 80 && r.Top < 330 || r.Left < 400 && r.Bottom > 946 || r.Right > 1510 && r.Bottom > 1008 ||
                    r.Right > 1570 && r.Bottom > 203 && r.Top < 600;
                bool Covered(Point p, int bottom)
                {
                    foreach (var face in view.Obstacles)
                        if (face.Bounds.Bottom > bottom && face.Bounds.Contains(p) && face.Contour.Length >= 3 &&
                            Cv2.PointPolygonTest(face.Contour, new Point2f(p.X, p.Y), false) >= 0) return true;
                    return false;
                }
                void Place(string name, Kind kind, Rect source, bool ui, SceneRole role = SceneRole.Visible,
                    List<Point>? materials = null, ScenePreview? hint = null)
                {
                    int center = source.Left + source.Width / 2, y = source.Top + source.Height / 2;
                    if (kind == Kind.Monster && !ui && Covered(new Point(center, y), source.Bottom)) return;

                    var previous = Match(name, kind, source, ui, role);
                    double desired = hint is { } target ? Math.Clamp(20 - target.Range / 9, 15, 19)
                        : ui ? 17 : 12 + 7 * Depth(view, source);
                    // A dead band prevents tiny depth changes at a rounding
                    // threshold from repeatedly switching glyphs and box size.
                    int size = previous is { } match && Math.Abs(match.Size - desired) < .85
                        ? match.Size : (int)Math.Round(desired);
                    int h = size + 15, w = 34 + (size + 1) * Math.Min(name.Length, 14);
                    if (materials is { Count: > 1 }) w += 2 * size + 4;
                    if (hint != null)
                    {
                        int radius = size + 2;
                        source = new Rect(center - radius, y - radius, radius * 2 + 1, radius * 2 + 1);
                        h = 2 * size + 14;
                        w = Math.Max(94, 18 + (size - 1) * (Math.Min(14, name.Length) + 5));
                    }
                    bool Try(Anchor side, int shift = 0)
                    {
                        var (x, top) = side switch
                        {
                            Anchor.Above => (center - w / 2, source.Top - h - (kind == Kind.Monster ? 46 : 9)),
                            Anchor.Left => (source.Left - w - 9, (hint == null ? source.Top : y) - h / 2),
                            Anchor.Right when ui => (source.Right + 12, y - h / 2),
                            Anchor.Right => (source.Right + 9, (hint == null ? source.Top : y) - h / 2),
                            _ => ((ui ? 960 : center) - w / 2, source.Bottom + 9)
                        };
                        top += shift;
                        if (side is Anchor.Above or Anchor.Below) x = Math.Clamp(x, 10, Width - w - 10);
                        if (x < 8 || top < 8 || x + w > Width - 8 || top + h > Height - 48) return false;
                        Rect pad = new(x - 5, top - 4, w + 10, h + 8);
                        if (Hud(pad)) return false;
                        foreach (var other in _labels)
                            if ((pad & other.Box).Width > 0 || other.Hint != null && (pad & other.Source).Width > 0)
                                return false;
                        foreach (var p in line)
                            if (pad.Contains(p)) return false;
                        foreach (var entity in view.Entities)
                            if ((pad & entity.Bounds).Width > 0) return false;
                        foreach (var face in view.Obstacles)
                            if ((pad & face.Bounds).Width > 0) return false;
                        _labels.Add(new(name, new(x, top, w, h), kind, source, ui, side, size, materials, hint, role, shift));
                        return true;
                    }

                    if (previous is { } old && Try(old.Side, old.Shift)) return;
                    if (hint != null)
                    {
                        if (!Try(Anchor.Below) && !Try(Anchor.Above) && !Try(Anchor.Right)) Try(Anchor.Left);
                        return;
                    }
                    if (ui)
                    {
                        // Never move a row/bar hint into the world.
                        if (!Try(Anchor.Right) && kind == Kind.Monster) Try(Anchor.Below);
                    }
                    else
                    {
                        if (Try(Anchor.Above) || materials != null && Try(Anchor.Below)) return;
                        if (Try(Anchor.Left) || Try(Anchor.Right)) return;
                        if (materials == null) Try(Anchor.Below);
                        else if (!Try(Anchor.Below, h + 8)) Try(Anchor.Above, -h - 8);
                    }
                }

                foreach (var obstacle in view.Obstacles)
                    if (obstacle.Contour.Length >= 3) Place("障碍物", Kind.Obstacle, obstacle.Bounds, false);

                if (view.Entities.Length == 0 && view.Upcoming == null && view.Current == null) return;
                // Cluster only local world observations. Each glow follows its
                // own current image point, including on the first detection.
                List<(string Name, SceneRole Role, Rect Box, List<Point> Points)> groups = [];
                foreach (var e in view.Entities.Where(e => e.Identified && !string.IsNullOrWhiteSpace(e.Name))
                    .OrderBy(e => e.IsUi).ThenBy(e => e.Role == SceneRole.Visible).ThenBy(e => e.Role).ThenBy(e => e.Bounds.Left))
                {
                    var kind = e.Monster ? Kind.Monster : Kind.Material;
                    if (!e.Monster && !e.IsUi)
                    {
                        var box = e.Bounds;
                        Point at = new(box.Left + box.Width / 2, box.Top + box.Height / 2);
                        if (Hud(new Rect(at.X - 6, at.Y - 6, 13, 13)) || Covered(at, box.Bottom)) continue;
                        int index = groups.FindIndex(g => g.Name == e.Name && g.Role == e.Role && (g.Box | box).Width < 336 &&
                            g.Points.Any(p => Math.Abs(p.X - at.X) <= 126 && Math.Abs(p.Y - at.Y) <= 88));
                        if (index < 0) groups.Add((e.Name, e.Role, box, [at]));
                        else
                        {
                            var group = groups[index];
                            if (group.Points.Any(p => Math.Abs(p.X - at.X) < 12 && Math.Abs(p.Y - at.Y) < 12)) continue;
                            group.Points.Add(at);
                            groups[index] = (e.Name, e.Role, group.Box | box, group.Points);
                        }
                        continue;
                    }
                    if (e.IsUi && !e.Monster && groups.Any(g => g.Name == e.Name && g.Role == e.Role)) continue;
                    if (_labels.Any(l => l.Kind == kind && l.Text == e.Name && l.Role == e.Role &&
                        (e.IsUi || (l.Source & e.Bounds).Width > 0))) continue;
                    Place(e.Name, kind, e.Bounds, e.IsUi, e.Role);
                }
                foreach (var group in groups) Place(group.Name, Kind.Material, group.Box, false, group.Role, group.Points);

                // Route symbols have no detector track. Preserve the measured
                // anchors above, then offset conflicting route symbols locally.
                void Cue(ScenePreview? input, SceneRole role)
                {
                    if (input is not { } target || string.IsNullOrWhiteSpace(target.Name) ||
                        !double.IsFinite(target.Range) || target.Range < 0 || target.Edge is < -1 or > 1 ||
                        target.X is < 24 or > Width - 24 || target.Y is < 24 or > Height - 24) return;
                    int count = _labels.Count;
                    ReadOnlySpan<int> offsets = [0, -58, 58, -116, 116, 174, 232, 290, 348];
                    foreach (int delta in offsets)
                    {
                        int y = target.Y + delta;
                        if (y is < 32 or > Height - 70 || target.Edge != 0 && y is < 330 or > 870) continue;
                        var marker = new Rect(target.X - 23, y - 23, 47, 47);
                        if (Hud(marker) ||
                            _labels.Any(l => (l.Box & marker).Width > 0 || (l.Source & marker).Width > 0) ||
                            view.Entities.Any(e => (e.Bounds & marker).Width > 0)) continue;
                        Place(target.Name, Kind.Upcoming, marker, false, role, hint: target with { Role = role, Y = y });
                        if (_labels.Count > count) return;
                    }
                }
                Cue(view.Current, SceneRole.Current);
                Cue(view.Upcoming, SceneRole.Next);
            }

            private static Scalar Accent(Label label) => label.Role switch
            {
                SceneRole.Current => new Scalar(116, 253, 91, 255),
                SceneRole.Next => new Scalar(157, 236, 115, 245),
                _ when label.Kind == Kind.Obstacle => new Scalar(69, 218, 255, 255),
                _ when label.Kind == Kind.Monster => new Scalar(119, 128, 255, 255),
                _ => new Scalar(255, 213, 126, 255)
            };

            private void Leaders(Mat pixels, Label label)
            {
                if (label.Materials == null) return;
                var box = label.Box;
                var ink = Accent(label);
                bool hollow = label.Role == SceneRole.Next;
                foreach (var p in label.Materials)
                {
                    var at = Local(p);
                    var end = Local(new Point(Math.Clamp(p.X, box.Left + 8, box.Right - 8),
                        Math.Clamp(p.Y, box.Top + 5, box.Bottom - 5)));
                    Cv2.Line(pixels, at, end, new Scalar(26, 22, 7, 135), Stroke(2), LineTypes.AntiAlias);
                    Cv2.Line(pixels, at, end, ink, Stroke(1), LineTypes.AntiAlias);
                    Cv2.Circle(pixels, at, Stroke(6), new Scalar(35, 26, 16, 169), -1, LineTypes.AntiAlias);
                    Cv2.Circle(pixels, at, Stroke(hollow ? 4 : 3), ink, hollow ? Stroke(1.6) : -1, LineTypes.AntiAlias);
                }
            }

            private void RouteIcon(Mat pixels, ScenePreview hint, int size, Scalar ink)
            {
                bool current = hint.Role == SceneRole.Current;
                var center = Local(new Point(hint.X, hint.Y));
                int radius = Stroke(size + 2);
                Cv2.Circle(pixels, center, radius + Stroke(2), new Scalar(27, 17, 5, 170), -1, LineTypes.AntiAlias);
                Cv2.Circle(pixels, center, radius, new Scalar(41, 55, 20, 211), -1, LineTypes.AntiAlias);
                Cv2.Circle(pixels, center, radius, ink, Stroke(current ? 3 : 1.2), LineTypes.AntiAlias);
                int r = Stroke(size * .57);
                Point At(int x, int y) => new(center.X + x, center.Y + y);
                int tip = hint.Edge * r * 2 / 3;
                Point[] glyph = hint.Edge == 0 ? [At(0, -r), At(r, 0), At(0, r), At(-r, 0)]
                    : [At(-tip, -r), At(tip, 0), At(-tip, r)];
                if (current && hint.Edge == 0) Cv2.FillConvexPoly(pixels, glyph, ink, LineTypes.AntiAlias);
                else Cv2.Polylines(pixels, new[] { glyph }, hint.Edge == 0, ink,
                    Stroke(current ? 3.2 : 1.8), LineTypes.AntiAlias);
            }

            private NativeRect TextArea(Label label)
            {
                var box = label.Box;
                var p = Local(box.TopLeft);
                return new() { Left = p.X + Scale(label.Hint == null ? 26 : 6), Top = p.Y + Scale(1),
                    Right = p.X + Scale(box.Width - 6), Bottom = p.Y + Scale(box.Height - 1) };
            }

            private nint Font(int height)
            {
                if (_fonts.TryGetValue(height, out var cached)) return cached;
                var font = CreateFontW(-height, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 4, 0, "Microsoft YaHei UI");
                if (font == 0) throw new InvalidOperationException();
                return _fonts[height] = font;
            }

            private unsafe void DrawLabels(Mat pixels)
            {
                if (_labels.Count == 0) return;
                foreach (var label in _labels) Leaders(pixels, label);
                foreach (var label in _labels)
                {
                    var box = label.Box;
                    var body = new Scalar(35, 26, 16, 212);
                    var accent = Accent(label);
                    var left = Local(box.TopLeft);
                    Point At(int dx, int dy) => new(left.X + Scale(dx), left.Y + Scale(dy));
                    int w = box.Width, h = box.Height;
                    Point[] panel = [At(0, 6), At(6, 0), At(w - 6, 0), At(w, 6),
                        At(w, h - 6), At(w - 6, h), At(6, h), At(0, h - 6)];
                    Cv2.FillConvexPoly(pixels, panel, body, LineTypes.AntiAlias);
                    if (label.Hint is { } hint)
                    {
                        RouteIcon(pixels, hint, label.Size, accent);
                        continue;
                    }
                    int middle = h / 2;
                    if (label.Kind == Kind.Obstacle)
                    {
                        Cv2.Line(pixels, At(14, middle - 8), At(14, middle + 1), accent, Stroke(4), LineTypes.AntiAlias);
                        Cv2.Circle(pixels, At(14, middle + 7), Stroke(2), accent, -1, LineTypes.AntiAlias);
                    }
                    else if (label.Kind == Kind.Monster)
                        Cv2.Circle(pixels, At(14, middle), Stroke(4), accent,
                            label.Role == SceneRole.Next ? Stroke(1.6) : -1, LineTypes.AntiAlias);
                    else
                    {
                        Point[] gem = [At(14, middle - 6), At(19, middle), At(14, middle + 6), At(9, middle)];
                        if (label.Role == SceneRole.Next)
                            Cv2.Polylines(pixels, new[] { gem }, true, accent, Stroke(1.5), LineTypes.AntiAlias);
                        else Cv2.FillConvexPoly(pixels, gem, accent, LineTypes.AntiAlias);
                    }
                }

                nint previous = 0;
                try
                {
                    foreach (var label in _labels)
                    {
                        var old = SelectObject(_dc, Font(Stroke(label.Size)));
                        if (previous == 0) previous = old;
                        var area = TextArea(label);
                        if (label.Hint is { } hint)
                        {
                            var distance = area;
                            area.Top = distance.Bottom = (area.Top + area.Bottom) / 2;
                            SetTextColor(_dc, 0xfffbf4u);
                            DrawTextW(_dc, $"{hint.Range:F0} 米", -1, ref distance, 0x8825);
                            SelectObject(_dc, Font(Stroke(label.Size - 2)));
                            SetTextColor(_dc, 0x9cf885u);
                            string prefix = label.Role == SceneRole.Current ? "当前" : "下一处";
                            DrawTextW(_dc, $"{prefix} · {label.Text}", -1, ref area, 0x8825);
                            continue;
                        }
                        SetTextColor(_dc, label.Role != SceneRole.Visible ? 0xa3ff86u : label.Kind switch
                        {
                            Kind.Obstacle => 0x79eaffu,
                            Kind.Monster => 0x999dffu,
                            _ => 0xffde9du
                        });
                        DrawTextW(_dc, label.Caption, -1, ref area, 0x8825);
                    }
                }
                finally { if (previous != 0) SelectObject(_dc, previous); GdiFlush(); }

                // GDI glyph coverage can zero the alpha byte. Repair only the
                // text cells, all inset on a known translucent background.
                var buffer = new Span<Vec4b>((void*)_pixels, checked(_width * _height));
                foreach (var label in _labels)
                {
                    var area = TextArea(label);
                    for (int y = area.Top; y < area.Bottom; y++)
                    {
                        var row = buffer.Slice(y * _width + area.Left, area.Right - area.Left);
                        foreach (ref var pixel in row)
                            pixel.Item3 = Math.Max((byte)212, Math.Max(pixel.Item0, Math.Max(pixel.Item1, pixel.Item2)));
                    }
                }
            }
        }
    }
}
