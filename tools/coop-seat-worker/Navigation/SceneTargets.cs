namespace SoulLink.CoopSeat;

// The route owns the two display slots. Recognition owns the measured boxes.
// Re-assign after optical flow every frame so no old green label can survive
// a node change, retry, teleport or role change on the same object.
internal sealed class SceneTargets : IDisposable
{
    internal readonly record struct Window(SeatWaypoint? Current, SeatWaypoint? Next, WorldPoint? Arrival);
    private sealed record Goal(string Name, WorldPoint At, bool? Monster, int Count);
    private readonly record struct View(WorldPoint Here, double Sin, double Cos, int Feet, int Span)
    {
        internal ScenePreview Project(WorldPoint point, string name, SceneRole role)
        {
            double dx = Here.X - point.X, dy = Here.Y - point.Y;
            double forward = dx * Cos + dy * Sin, side = dy * Cos - dx * Sin;
            double depth = 4.5 + Math.Max(0, forward);
            double x = 960 + 1012 * side / depth;
            double y = Feet - Span * Math.Max(0, forward) / depth - 36;
            int edge = forward < -.7 || x is < 48 or > 1872 ? (side < 0 ? -1 : 1) : 0;
            return new(name, edge == 0 ? (int)Math.Round(x) : 960 + 900 * edge,
                edge == 0 ? Math.Clamp((int)Math.Round(y), 300, 780) : edge > 0 ? 646 : 500,
                Here.DistanceTo(point), edge, role);
        }
    }

    internal static Window Select(SeatWaypoint[] nodes, int i, WorldPoint? arrival)
    {
        static bool GoalNode(SeatWaypoint p) => p.Type is "path" or "target" or "orientation" &&
            (p.Type == "target" || p.SceneTarget != null || p.Action is "fight" or "pick_around" ||
             p.Action.EndsWith("_collect", StringComparison.Ordinal));
        var active = nodes[i];
        if (active.Type == "teleport") return default;
        SeatWaypoint? next = null;
        for (int k = i + 1; k < nodes.Length; k++)
        {
            if (nodes[k].Type == "teleport" || nodes[k].EditorLayer != active.EditorLayer) break;
            if (GoalNode(nodes[k])) { next = nodes[k]; break; }
        }
        return new(GoalNode(active) ? active : null, next, arrival);
    }

    private readonly SceneHintIndex? index;
    internal SceneTargets(SceneHintIndex? hints = null) => index = hints;
    private Window cached;
    private int floor = -1;
    private int landingFloor = -1;
    private bool allowFit;
    private double expectedHeading;
    private Goal? active, next;
    private View view;
    private long lastFix = long.MinValue;
    private WorldPoint lastPoint;
    internal ScenePreview? Current { get; private set; }
    internal ScenePreview? Next { get; private set; }

    private Goal? Resolve(SeatWaypoint? node)
    {
        if (node == null) return null;
        bool fight = node.Action == "fight";
        bool pickup = node.Action == "pick_around" || node.Action.EndsWith("_collect", StringComparison.Ordinal);
        bool? monster = fight ? true : pickup ? false : null;
        var at = node.Point;
        string fallback = node.SceneTarget ?? (fight ? "战斗点" : pickup ? "采集点" : "目标点");
        var candidates = index?.Near(at, floor, fight ? 8 : 5) ?? [];
        candidates.RemoveAll(p => monster.HasValue && p.Monster != monster ||
            node.SceneTarget != null && p.Name != node.SceneTarget);
        bool titled = candidates.Any(p => node.SceneTitle?.Contains(p.Name, StringComparison.Ordinal) == true);
        if (titled && node.SceneTarget == null)
            candidates.RemoveAll(p => !node.SceneTitle!.Contains(p.Name, StringComparison.Ordinal));
        if (!titled && node.SceneTarget == null)
            candidates.RemoveAll(p => p.Point.DistanceTo(at) > (fight ? 5 : pickup ? 3 : 1.5));
        // One category only, with no conflicting near neighbour. A bare route
        // stop is never turned into an arbitrary monster or pickup by distance.
        if (candidates.Count == 0 || !pickup && !fight && !titled && node.SceneTarget == null ||
            candidates.Any(p => p.Name != candidates[0].Name || p.Monster != candidates[0].Monster))
            return new(fallback, at, monster, node.SceneTarget != null ? 1 : 0);
        var item = candidates.MinBy(p => p.Point.DistanceTo(at));
        int count = candidates.Count(p => p.Point.DistanceTo(item.Point) <= 3);
        return new(item.Name, item.Point, item.Monster, Math.Min(count, 6));
    }

    internal SceneHint[] Update(Window window, WorldPoint here, double heading, int feet, int span,
        long stamp, bool reliable, bool detect)
    {
        Current = Next = null;
        allowFit = false;
        if (!double.IsFinite(here.X) || !double.IsFinite(here.Y)) return [];
        if (reliable) { lastFix = stamp; lastPoint = here; }
        else if (lastFix == long.MinValue || stamp - lastFix is < 0 or > 400 || here.DistanceTo(lastPoint) > 4) return [];
        var (sin, cos) = Math.SinCos(heading * Math.PI / 180);
        view = new(here, sin, cos, feet, span);
        if (cached.Arrival != window.Arrival) landingFloor = index?.Layer(window.Arrival) ?? -1;
        int layer = landingFloor;
        if (window.Arrival is { } entry && entry.DistanceTo(here) > (layer > 0 ? 64 : 256)) layer = -1;
        if (cached != window || floor != layer)
        {
            cached = window;
            floor = layer;
            active = Resolve(window.Current);
            next = Resolve(window.Next);
        }
        allowFit = reliable && layer >= 0;
        expectedHeading = heading;
        if (!double.IsFinite(heading)) return [];
        ProjectGoals();
        if (!detect || !reliable || index == null || layer < 0) return [];
        // Nearby off-route priors may accelerate recognition, never create a label.
        List<SceneHint> hints = [];
        foreach (var item in index.Near(here, layer, 32))
        {
            var p = view.Project(item.Point, item.Name, SceneRole.Visible);
            if (p.Edge == 0) hints.Add(new(item.Name, p.X, p.Range, item.Monster));
        }
        return hints.ToArray();
    }

    private void ProjectGoals()
    {
        if (active != null) Current = view.Project(active.At, active.Name, SceneRole.Current);
        if (next != null && (active == null || active.Name != next.Name || active.At.DistanceTo(next.At) > .4))
            Next = view.Project(next.At, next.Name, SceneRole.Next);
    }

    // A missing camera sector can be recovered for DISPLAY ONLY from a
    // unique cluster of three or more independently identified static items.
    // Fit yaw to their centroid, then test the projected spread and residuals.
    // No inferred bearing or position is ever sent to the movement controller.
    private bool FitCluster(Goal? goal, SceneEntity[] labels)
    {
        if (index == null || goal is not { Monster: false, Count: >= 3 } ||
            view.Here.DistanceTo(goal.At) is < 5 or > 32) return false;
        var seen = labels.Where(e => e.Name == goal.Name && !e.IsUi && !e.Monster &&
            e.Identified && e.Confidence >= .95).Select(e => e.Bounds).ToArray();
        if (seen.Length != goal.Count || seen.Max(r => r.Bottom) - seen.Min(r => r.Bottom) > 120) return false;
        var local = index.Near(view.Here, floor, 36).Where(t => !t.Monster && t.Name == goal.Name).ToArray();
        var group = local.Where(t => t.Point.DistanceTo(goal.At) <= 3).ToArray();
        if (group.Length != seen.Length || local.Length > 48) return false;
        foreach (var rival in local)
            if (rival.Point.DistanceTo(goal.At) > 3 &&
                local.Count(t => t.Point.DistanceTo(rival.Point) <= 3) >= seen.Length) return false;
        double dx = view.Here.X - group.Average(t=>t.Point.X);
        double dy = view.Here.Y - group.Average(t=>t.Point.Y);
        var actual = seen.Select(b => b.X + b.Width / 2).Order().ToArray();
        double u = (actual.Average() - 960) / 1012;
        double offset = 4.5 * u / (double.Hypot(dx,dy) * Math.Sqrt(1 + u*u));
        if (Math.Abs(offset) >= 1) return false;
        double angle = Math.Atan2(dy,dx) - Math.Atan(u) - Math.Asin(offset);
        if (double.IsFinite(expectedHeading) &&
            Math.Abs(SeatVision.AngleDifference(angle * 180 / Math.PI, expectedHeading)) > 28) return false;
        var fit = view with { Sin = Math.Sin(angle), Cos = Math.Cos(angle) };
        var projected = group.Select(t => fit.Project(t.Point, t.Name, SceneRole.Visible)).OrderBy(t => t.X).ToArray();
        double width = actual[^1] - actual[0], predicted = projected[^1].X - projected[0].X;
        if (predicted < 36 || width < predicted * .56 || width > predicted * 1.95 ||
            projected.Where((t,i) => t.Edge != 0 || Math.Abs(t.X - actual[i]) > 54).Any()) return false;
        view = fit;
        return true;
    }

    internal void Assign(SceneEntity[] visible, bool cameraKnown = true)
    {
        if (visible.Length == 0) return;
        // The tracker owns the entity instances, so replace array entries only.
        for (int i = 0; i < visible.Length; i++)
            if (visible[i].Role != SceneRole.Visible) visible[i] = visible[i] with { Role = SceneRole.Visible };
        if (!cameraKnown && allowFit && visible.Length >= 3 && (FitCluster(active, visible) || FitCluster(next, visible)))
            ProjectGoals();
        var a = Current;
        if (Assign(visible, active, Current, Next)) Current = null;
        if (Assign(visible, next, Next, a)) Next = null;
    }

    private static bool Assign(SceneEntity[] labels, Goal? goal, ScenePreview? preview, ScenePreview? other)
    {
        if (goal == null || goal.Count == 0 || preview is not { Edge: 0 } p || p.Range > 65) return false;
        int locked = 0;
        while (locked < goal.Count)
        {
            int best = -1;
            double score = double.MaxValue;
            for (int i = 0; i < labels.Length; i++)
            {
                var e = labels[i];
                if (!e.Identified || e.IsUi || e.Role != SceneRole.Visible || e.Name != p.Name ||
                    goal.Monster.HasValue && goal.Monster != e.Monster) continue;
                int x = e.Bounds.X + e.Bounds.Width / 2;
                if (Math.Abs(x - p.X) > Math.Clamp(120 + 1900 / (p.Range + 4.5), 130, 360)) continue;
                double Error(ScenePreview t) => Math.Abs(x - t.X) + .32 * Math.Abs(e.Bounds.Bottom - t.Y);
                double error = Error(p);
                if (other is { Edge: 0 } rival && rival.Name == p.Name && Error(rival) <= error + 12) continue;
                if (locked > 0 && !labels.Any(n => n.Role == p.Role &&
                    Math.Abs(n.Bounds.Bottom - e.Bounds.Bottom) < 120 &&
                    Math.Abs(n.Bounds.X + n.Bounds.Width / 2 - x) < 166)) continue;
                if (error < score) (best, score) = (i, error);
            }
            if (best < 0) break;
            labels[best] = labels[best] with { Role = p.Role };
            locked++;
        }
        return locked > 0;
    }

    internal void Reset()
    {
        Current = Next = null;
        cached = default;
        active = next = null;
        allowFit = false;
        landingFloor = -1;
        lastFix = long.MinValue;
    }

    public void Dispose() => index?.Dispose();
}
