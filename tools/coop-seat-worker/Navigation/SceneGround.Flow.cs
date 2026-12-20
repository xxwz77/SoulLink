using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SceneGround
{
    // Reduced version of 8b96 ObstacleScan.Slope. One retained small luma
    // image, no work on turns, and no features above the nearby ground.
    private const int FlowCount = 72;
    private readonly Mat _reference = new(), _mask = new(Height, Width, MatType.CV_8UC1);
    private WorldPoint _anchor;
    private long _flowAt;
    private int _flowFeet;
    private double _axis;
    private double? _candidate;

    private void TrackPlane(double sin, double cos, bool feetSeen)
    {
        double? estimate = null;
        if (feetSeen && _flowFeet > 0 && _stamp - _flowAt is > 0 and <= 340 &&
            Math.Abs(SeatVision.AngleDifference(_heading, _axis)) <= 2 && Math.Abs(_feet - _flowFeet) <= 7)
        {
            double distance = _anchor.DistanceTo(_here);
            if (distance < .5 && _stamp - _flowAt < 220) return;
            double forward = (_anchor.X - _here.X) * cos + (_anchor.Y - _here.Y) * sin;
            if (distance is >= .5 and <= 3 && forward >= .985 * distance)
                estimate = MeasureSpan(forward);
        }
        if (estimate is double span && _candidate is double first && Math.Abs(span - first) <= 14)
            _span += Math.Clamp(((first + span) * .5 - _span) * .35, -6, 6);
        else _span += (SpanY - _span) * .24;
        _candidate = estimate;
        _flowFeet = feetSeen ? _feet : 0;
        if (!feetSeen) return;
        _gray.CopyTo(_reference);
        _anchor = _here;
        _axis = _heading;
        _flowAt = _stamp;
        var mask = _mask.AsSpan<byte>();
        mask.Clear();
        for (int x = 16; x < Width - 16; x += 8)
        {
            if (Math.Abs(x + 4 - Center) < 40) continue;
            int top = Math.Max(_feet - 80, _limits[x / 8] + 8);
            for (int y = top; y < _feet; y++) mask.Slice(y * Width + x, 8).Fill(255);
        }
    }

    private double? MeasureSpan(double forward)
    {
        var points = Cv2.GoodFeaturesToTrack(_reference, FlowCount, .005, 7, _mask, 3, false, .04);
        if (points.Length < 12) return null;
        Point2f[] moved = [], back = [];
        Cv2.CalcOpticalFlowPyrLK(_reference, _gray, points, ref moved, out var ok, out var error, new Size(15, 15), 2);
        Cv2.CalcOpticalFlowPyrLK(_gray, _reference, moved, ref back, out var reverse, out var residual, new Size(15, 15), 2);
        Span<Flow> tracks = stackalloc Flow[FlowCount];
        int count = 0;
        for (int i = 0; i < points.Length; i++)
        {
            var a = points[i];
            var b = moved[i];
            if (ok[i] == 0 || reverse[i] == 0 || error[i] >= 14 || residual[i] >= 14 ||
                a.DistanceTo(back[i]) >= .9 || b.X is <= 10 or >= Width - 10 ||
                b.Y >= Height - 6 || b.Y < _limits[(int)b.X / 8] + 6) continue;
            double expansion = (b.X - a.X) / (a.X - Center);
            if (expansion is <= .03 or >= .58 || b.Y - a.Y <= 1.6) continue;
            double span = _flowFeet - a.Y + (b.Y - a.Y) / expansion;
            if (double.IsFinite(span)) tracks[count++] = new(expansion, a.Y, span, a.X < Center);
        }
        return Fit(tracks[..count], _flowFeet, forward) is double fitted
            ? Math.Clamp(fitted + _feet - _flowFeet, 90, 164) : null;
    }

    private readonly record struct Flow(double Rate, double Row, double Span, bool Left);

    private static double Middle(Span<double> values)
    {
        values.Sort();
        return .5 * (values[(values.Length - 1) / 2] + values[values.Length / 2]);
    }

    private static (double Rate, double Row, double Span) Band(ReadOnlySpan<Flow> group)
    {
        Span<double> rows = stackalloc double[group.Length], spans = stackalloc double[group.Length];
        for (int i = 0; i < group.Length; i++)
        {
            rows[i] = group[i].Row;
            spans[i] = group[i].Span;
        }
        return (.5 * (group[(group.Length - 1) / 2].Rate + group[group.Length / 2].Rate),
            Middle(rows), Middle(spans));
    }

    // The near and far bands must agree after removing vertical pan.
    // A coherent apparent flow on only one wall is insufficient.
    private static double? Fit(Span<Flow> tracks, int feet, double forward)
    {
        Span<double> left = stackalloc double[FlowCount], right = stackalloc double[FlowCount];
        int l = 0, r = 0, n = 0, near = 0;
        foreach (var t in tracks)
        {
            if (t.Span is <= 65 or >= 350) continue;
            if (t.Left) left[l++] = t.Span;
            else right[r++] = t.Span;
            if (t.Row >= feet - 60) near++;
            tracks[n++] = t;
        }
        if (l < 4 || r < 4 || n < 12 || n * 4 < tracks.Length * 3 || near < 3) return null;
        double a = Middle(left[..l]), b = Middle(right[..r]), span = (a + b) * .5;
        if (Math.Abs(a - b) > span * .11) return null;
        tracks = tracks[..n];
        tracks.Sort(static (p, q) => p.Rate.CompareTo(q.Rate));
        var far = Band(tracks[..(n / 3)]);
        var close = Band(tracks[(n - n / 3)..]);
        if (close.Row - far.Row < 10 || close.Rate < far.Rate * 1.17) return null;
        double pan = (far.Span - close.Span) * far.Rate * close.Rate / (close.Rate - far.Rate);
        if (Math.Abs(pan) > 2.5) return null;
        int consistent = 0;
        for (int i = 0; i < n; i++)
        {
            var t = tracks[i];
            if (Math.Abs(t.Span - span) < span * .08) consistent++;
            left[i] = forward * (1 + (t.Row - feet) / span) * (1 + 1 / t.Rate);
        }
        if (consistent * 2 <= n) return null;
        double distance = Middle(left[..n]);
        if (distance is < 3 or > 14) return null;
        for (int i = 0; i < n; i++) left[i] = Math.Abs(left[i] - distance);
        if (Middle(left[..n]) > distance * .23) return null;
        return Math.Clamp(close.Span - pan / close.Rate, Math.Min(SpanY, span), Math.Max(SpanY, span));
    }
}
