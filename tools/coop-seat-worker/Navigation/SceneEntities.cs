using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Screen-space evidence only. Bounds enclose the observed pixels (including
// a nameplate or an interaction row), never a predicted foot or world point.
internal sealed partial record SceneEntity(string Name, Rect Bounds, bool Monster, double Confidence)
{
    internal bool IsUi { get; init; }
    internal bool Identified { get; init; }
}

internal sealed partial class SceneEntities : IDisposable
{
    private enum Source { Bar, Boss, Pickup, MonsterShape, ItemShape, Crystal, Flower }
    private sealed record Hit(Source Source, Rect Box, Ink? Label = null, string? Name = null, double Score = 0)
    {
        internal Track History = new();
        internal bool Immediate { get; init; }
    }

    private sealed class Track
    {
        internal long Since, LastRead, LastTry;
        internal string? Text, Confirmed;

        internal void Record(string? name, long stamp)
        {
            Confirmed = name == Text && stamp - LastRead is >= 80 and <= 650 ? name : null;
            Text = name;
            LastRead = stamp;
        }
    }

    private static readonly Rect FieldView = new(0, 140, 1600, 800);

    private static bool Anticipated(Hit hit, SceneHint[]? hints)
    {
        if (hit.Source is not (Source.Crystal or Source.Flower) || hints == null) return false;
        int x = hit.Box.X + hit.Box.Width / 2;
        foreach (var hint in hints)
            if (!hint.Monster && hint.Name == hit.Name && hint.Range > 0 &&
                hint.Range <= (hit.Source == Source.Crystal ? 32 : 20) &&
                hint.X is >= 0 and < 1920 && Math.Abs(hint.X - x) <= Math.Clamp(hit.Box.Width * 2, 76, 160))
                return true;
        return false;
    }

    private List<Hit> previous = [];
    private long lastTime;
    private Mat? prompt;
    private bool disposed;

    internal void Reset()
    {
        // Late OCR jobs can update only their own, now detached Track instances.
        previous.Clear();
        lastTime = 0;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Reset();
        stop.Cancel();
        pending?.GetAwaiter().GetResult();
        stop.Dispose();
        prompt?.Dispose();
        engine = null;
    }

    internal SceneEntity[] Observe(Mat frame, long now, SceneHint[]? hints = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (frame.Width != 1920 || frame.Height != 1080 || frame.Type() != MatType.CV_8UC3)
        {
            Reset();
            return [];
        }

        if (now - lastTime is <= 0 or > 350) Reset();
        lastTime = now;
        CompleteReads();

        List<Hit> current = [];
        bool menuVisible = PickupRows(frame, current);
        HealthBars(frame, current, menuVisible);
        Appearances(frame, current, menuVisible);
        Crystals(frame, current, menuVisible);
        Flowers(frame, current, menuVisible, hints);
        List<SceneEntity>? result = null;
        foreach (var hit in current)
        {
            // Require an unambiguous one-to-one correspondence. A crossing,
            // changed glyph, lost prompt or missed frame ends the old track.
            Hit? old = null;
            foreach (var other in previous)
            {
                if (!Same(hit, other)) continue;
                if (old != null) { old = null; break; }
                old = other;
            }
            if (old != null)
                foreach (var other in current)
                    if (other != hit && Same(other, old)) { old = null; break; }

            if (old == null) hit.History.Since = now;
            else hit.History = old.History;

            // Only unambiguous templates and fully resolved crystal facets
            // can stand alone. A new OCR, level or ordinary visual candidate
            // must outlive the capture cache (70 ms) before confirmation.
            if (now - hit.History.Since < 80 && !hit.Immediate && !Anticipated(hit, hints)) continue;
            string? name = hit.Name;
            if (name == null && now - hit.History.LastRead is > 0 and <= 450)
                name = hit.History.Confirmed;
            if (name == null && hit.Source != Source.Bar) continue;

            (result ??= []).Add(new SceneEntity(name ?? "未知怪物", hit.Box,
                hit.Source is Source.Bar or Source.Boss or Source.MonsterShape,
                hit.Name != null ? hit.Score : name != null ? .94 : .72)
            {
                IsUi = hit.Source is Source.Pickup or Source.Boss,
                Identified = name != null && hit.Source is not (Source.MonsterShape or Source.ItemShape)
            });
        }

        previous = current;
        SubmitReads(current, now);
        return result?.ToArray() ?? [];
    }

    private static bool Same(Hit a, Hit b)
    {
        if (a.Source != b.Source || a.Name != b.Name) return false;
        var l = a.Box;
        var r = b.Box;
        if (a.Source is Source.Crystal or Source.Flower)
        {
            // Closely spaced deposits must not inherit each other's age.
            int distance = Math.Clamp(Math.Min(l.Width, r.Width) * 3 / 4, 16, 42);
            return Math.Abs(l.X + l.Width / 2 - r.X - r.Width / 2) <= distance &&
                Math.Abs(l.Y + l.Height / 2 - r.Y - r.Height / 2) <= distance &&
                Math.Max(l.Height, r.Height) <= 1.5 * Math.Min(l.Height, r.Height);
        }
        bool row = a.Source == Source.Pickup;
        if (Math.Abs(l.X + l.Width / 2 - r.X - r.Width / 2) > (row ? 3 : 62) ||
            Math.Abs(l.Y - r.Y) > (row ? 3 : 42) ||
            Math.Max(l.Width, r.Width) > 2 * Math.Min(l.Width, r.Width)) return false;
        if (a.Name != null || a.Label == null && b.Label == null) return true;
        if (a.Label is not { } x || b.Label is not { } y || x.Width != y.Width || x.Height != y.Height)
            return false;

        // Check every character separately. A change to the first character
        // of e.g. 水史莱姆 must break the track even if the suffix is identical.
        for (int left = 0; left < x.Width; left += x.Height)
        {
            int right = Math.Min(x.Width, left + x.Height);
            int tolerance = (right - left) * x.Height / 15;
            for (int v = 0; v < x.Height; v++)
            for (int u = left; u < right; u++)
            {
                int i = v * x.Width + u;
                if (x.Pixels[i] != y.Pixels[i] && --tolerance < 0) return false;
            }
        }
        return true;
    }
}
