using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Display only. Every survivor was either detected on this frame or measured
// against its pixels. Neither the geometry nor the retained metadata is a new
// navigation observation.
internal sealed partial class SceneTracking : IDisposable
{
    private const int Width = 1920, Height = 1080;
    private static readonly Rect Screen = new(0, 0, Width, Height);
    private Mat previous = new(), current = new();
    private readonly Mat small = new(), flatBefore = new(), flatNow = new();
    private long last;
    private readonly List<Track> tracks = [];

    private sealed class Track(SceneObstacle? obstacle, SceneEntity? entity, long at)
    {
        internal readonly long Seen = at;
        internal bool Missed;
        internal double RetainedArea;
        internal SceneObstacle? Obstacle = obstacle;
        internal SceneEntity? Entity = entity;
        internal Rect Box => Obstacle?.Bounds ?? Entity!.Bounds;
        internal Point2f[] Face = Array.ConvertAll(obstacle?.Contour ?? Corners(entity!.Bounds),
            p => new Point2f(p.X, p.Y));

        private static Point[] Corners(Rect r) =>
            [new(r.Left, r.Top), new(r.Right - 1, r.Top),
             new(r.Right - 1, r.Bottom - 1), new(r.Left, r.Bottom - 1)];

        internal void Project(Point2f[] face)
        {
            Face = face;
            var points = Array.ConvertAll(face, p => new Point((int)Math.Round(p.X), (int)Math.Round(p.Y)));
            var box = Cv2.BoundingRect(points);
            if (Obstacle != null) Obstacle = Obstacle with { Contour = points, Bounds = box };
            else Entity = Entity! with { Bounds = box };
        }
    }

    internal void Reset()
    {
        tracks.Clear();
        last = 0;
    }

    public void Dispose()
    {
        Reset();
        previous.Dispose();
        current.Dispose();
        small.Dispose();
        flatBefore.Dispose();
        flatNow.Dispose();
    }

    internal (SceneObstacle[] Obstacles, SceneEntity[] Entities) Update(
        Mat frame, SceneObstacle[]? obstacles, SceneEntity[]? entities, long at)
    {
        if (frame.Width != Width || frame.Height != Height || frame.Type() != MatType.CV_8UC3)
        {
            Reset();
            return ([], []);
        }
        if (at - last is <= 0 or > 200) Reset();
        last = at;
        // null skips detection. An empty array consumes the one allowed miss.
        if (tracks.Count == 0 && obstacles is not { Length: > 0 } &&
            entities?.Any(e => e.Identified) != true) return ([], []);

        Cv2.Resize(frame, small, new Size(Width / 2, Height / 2), interpolation: InterpolationFlags.Linear);
        Cv2.CvtColor(small, current, ColorConversionCodes.BGR2GRAY);
        if (tracks.Count > 0 && Cut(previous, current)) tracks.Clear();

        List<Track> fresh = [];
        if (obstacles != null)
            foreach (var o in obstacles)
                if (o.Contour.Length >= 3 && Valid(o.Bounds)) fresh.Add(new(o, null, at));
        if (entities != null)
            foreach (var e in entities)
                if (e.Identified && Valid(e.Bounds)) fresh.Add(new(null, e, at));

        // Preserve presentation order when detector confidence or depth ranks
        // change. Smooth detector quantization only after motion compensation.
        for (int i = 0; i < tracks.Count;)
        {
            var t = tracks[i];
            var before = t.Box;
            bool observed = t.Obstacle != null ? obstacles != null : entities != null;
            if (at - t.Seen > 340 || !Follow(t, frame))
            {
                tracks.RemoveAt(i);
                continue;
            }
            if (observed)
            {
                var next = Match(t, fresh);
                if (next != null)
                {
                    fresh.Remove(next);
                    if (t.Obstacle != null || t.Entity is { IsUi: false } && t.Box.Height > 17)
                        Refine(t, next);
                    tracks[i] = next;
                }
                else if (t.Missed || Replaced(t, obstacles, entities))
                {
                    tracks.RemoveAt(i);
                    continue;
                }
                else t.Missed = true;
            }
            t.RetainedArea = Overlap(before, t.Box);
            i++;
        }
        tracks.AddRange(fresh);
        // If one of two similar objects vanishes, both local searches may
        // converge on its neighbour. A single patch cannot support both.
        for (int i = tracks.Count - 1; i >= 0; i--)
        {
            var a = tracks[i];
            if (a.Seen == at) continue;
            for (int j = 0; j < tracks.Count; j++)
            {
                var b = tracks[j];
                if (i == j || a.Entity?.IsUi != b.Entity?.IsUi || Overlap(a.Box, b.Box) < .75) continue;
                if (b.Seen == at || b.RetainedArea > a.RetainedArea ||
                    b.RetainedArea == a.RetainedArea && j < i)
                {
                    tracks.RemoveAt(i);
                    break;
                }
            }
        }
        (previous, current) = (current, previous);
        List<SceneObstacle> faces = [];
        List<SceneEntity> labels = [];
        foreach (var track in tracks)
        {
            if (track.Obstacle != null) faces.Add(track.Obstacle);
            if (track.Entity != null) labels.Add(track.Entity);
        }
        return (faces.ToArray(), labels.ToArray());
    }

    private static bool Valid(Rect box) => box.Width > 0 && box.Height > 0 && (box & Screen) == box;

    private static double Overlap(Rect a, Rect b)
    {
        var r = a & b;
        return r.Width * r.Height / (double)Math.Max(1, Math.Max(a.Width * a.Height, b.Width * b.Height));
    }

    // A changed/unknown label or a replacement contour cancels the old one
    // immediately. Never attach a name to the nearest unrelated observation.
    private static bool Replaced(Track t, SceneObstacle[]? obstacles, SceneEntity[]? entities) =>
        t.Obstacle != null ? obstacles!.Any(o => Overlap(t.Box, o.Bounds) > .35) :
        entities!.Any(e => Overlap(t.Box, e.Bounds) > .35);

    private static Track? Match(Track t, List<Track> fresh)
    {
        Track? best = null;
        double score = .58;
        foreach (var other in fresh)
        {
            if (t.Entity?.Name != other.Entity?.Name || t.Entity?.IsUi != other.Entity?.IsUi ||
                t.Entity?.Monster != other.Entity?.Monster) continue;
            double overlap = Overlap(t.Box, other.Box);
            if (overlap > score) (best, score) = (other, overlap);
        }
        return best;
    }

    // Corresponding corners may have different indices and winding. Match
    // mutual nearest vertices first so alternating offsets cannot erode a
    // corner along its two edges. Extra vertices can match to a segment.
    private static void Refine(Track projected, Track detection)
    {
        var old = projected.Face;
        var measured = detection.Face;
        var fused = new Point2f[old.Length];
        for (int i = 0; i < old.Length; i++)
        {
            var p = old[i];
            var q = Vertex(p, measured);
            if (p.DistanceTo(q) > 10 || Vertex(q, old) != p) q = Nearest(p, measured);
            if (p.DistanceTo(q) > 10) return;
            fused[i] = new(p.X + .25f * (q.X - p.X), p.Y + .25f * (q.Y - p.Y));
        }
        foreach (var p in measured)
            if (p.DistanceTo(Nearest(p, old)) > 10) return;
        detection.Project(fused);
    }

    private static Point2f Vertex(Point2f p, Point2f[] path)
    {
        var nearest = path[0];
        double best = double.MaxValue;
        foreach (var q in path)
        {
            double d = p.DistanceTo(q);
            if (d < best) (nearest, best) = (q, d);
        }
        return nearest;
    }

    private static Point2f Nearest(Point2f p, Point2f[] path)
    {
        var a = path[^1];
        var nearest = a;
        double best = double.MaxValue;
        foreach (var b in path)
        {
            float x = b.X - a.X, y = b.Y - a.Y;
            float f = Math.Clamp(((p.X - a.X) * x + (p.Y - a.Y) * y) / Math.Max(1, x * x + y * y), 0, 1);
            var q = new Point2f(a.X + f * x, a.Y + f * y);
            double d = p.DistanceTo(q);
            if (d < best) (nearest, best) = (q, d);
            a = b;
        }
        return nearest;
    }
}
