using System.Numerics;
using System.Runtime.CompilerServices;

namespace SoulLink.CoopSeat;

internal enum NavMatchState { Matched, Pending, Lost, Recovered, Stale }
internal enum NavMatchReason
{
    None, OutOfOrder, Expired, MissingXY, UnconfirmedAnchor, NodeOrder,
    OutsideLocalProjection, OutsideProgressWindow, MultipleCandidates, UnconfirmedTurn, PreviousNode
}

// EdgeIndex is local to LegIndex. Fraction is the same parameter for XY and Z.
// The envelope of alternatives is diagnostic only. Never draw its midpoint.
internal sealed record NavMatch(int TeleportNodeId, int NodeId, long SampleMs, NavMatchState State,
    bool BreakBefore, Vector3? Position = null, float? MinZ = null, float? MaxZ = null,
    int LegIndex = -1, int EdgeIndex = -1, float Fraction = 0, Vector3? Direction = null,
    int CandidateCount = 0, NavMatchReason Reason = NavMatchReason.None);

// One cursor per account and teleport. Only the projection index is shared.
internal sealed class NavMatcher
{
    private readonly record struct Edge(int Leg, int Index, Vector3 A, Vector3 B,
        double Start, double Length, int Branch);
    private readonly record struct Node(int Order, int First, int End);
    private readonly record struct Hit(Edge Edge, float T, Vector3 Point, double Along, float Error, bool Blocked);

    private static Vector2 XY(Vector3 p) => new(p.X, p.Y);
    private sealed class Projection
    {
        internal readonly Dictionary<int, Node> Nodes = [];
        internal readonly Edge[] Edges;
        internal readonly double[] Turns;

        internal Projection(NavSection section)
        {
            if (!float.IsFinite(section.Anchor.LengthSquared()) || section.Legs.IsDefault)
                throw new InvalidDataException("三维区段缺少有效锚点或动作段。");
            var edges = new List<Edge>();
            var turns = new List<double>();
            var previous = section.Anchor;
            Vector2 heading = default;
            double along = 0;
            for (int i = 0; i < section.Legs.Length; i++)
            {
                var leg = section.Legs[i];
                if (leg.Points.IsDefaultOrEmpty || leg.Points.Length < 2 || leg.Points[0] != previous)
                    throw new InvalidDataException("三维动作段不连续。");
                bool same = i > 0 && section.Legs[i - 1].NodeId == leg.NodeId;
                if (!same && (Nodes.ContainsKey(leg.NodeId) || leg.NodeId == section.TeleportNodeId))
                    throw new InvalidDataException("三维路段节点顺序不唯一。");
                var node = same ? Nodes[leg.NodeId] : new Node(Nodes.Count, edges.Count, edges.Count);
                for (int j = 1; j < leg.Points.Length; j++)
                {
                    var next = leg.Points[j];
                    var delta = next - previous;
                    float length = delta.Length();
                    if (!float.IsFinite(length)) throw new InvalidDataException("三维坐标无效。");
                    // The preceding leg already indexes this location. XY alone
                    // cannot prove a trailing wait has begun on the same node.
                    if (same && length == 0 && leg.Motion == NavMotion.Wait) continue;
                    var horizontal = XY(delta);
                    if (horizontal != default)
                    {
                        // A reversal (including a landing bounded by two right angles)
                        // requires a position fix at the turn before accepting the return.
                        if (heading != default && Vector2.Dot(heading, horizontal) <= 0) turns.Add(along);
                        heading = horizontal;
                    }
                    else if (length > 0) heading = default;
                    edges.Add(new(i, j - 1, previous, next, along, length, turns.Count));
                    previous = next;
                    along += length;
                }
                Nodes[leg.NodeId] = node with { End = edges.Count };
            }
            Edges = edges.ToArray();
            Turns = turns.ToArray();
        }

        internal int FirstReachable(int first, int end, double lower)
        {
            while (first < end)
            {
                int mid = first + (end - first) / 2;
                if (Edges[mid].Start + Edges[mid].Length < lower) first = mid + 1;
                else end = mid;
            }
            return first;
        }
    }

    private static readonly ConditionalWeakTable<NavSection, Projection> Indices = new();
    private readonly NavSection section;
    private readonly Projection index;
    private readonly float speed, tolerance;
    private readonly long maxAge;
    private long latestMs;
    private int order, nextTurn;
    private double progress, furthest;
    private bool interrupted;
    internal NavMatch? LastTrusted { get; private set; }

    // Metres and metres/second. Only the compiled section supplies a landing disc.
    internal NavMatcher(NavSection section, float maxSpeed, float xyTolerance, long maxAgeMs = 1500)
    {
        if (!float.IsFinite(maxSpeed) || maxSpeed <= 0) throw new ArgumentOutOfRangeException(nameof(maxSpeed));
        if (!float.IsFinite(xyTolerance) || xyTolerance < 0) throw new ArgumentOutOfRangeException(nameof(xyTolerance));
        if (!float.IsFinite(section.VerifiedLandingRadius) || section.VerifiedLandingRadius < 0)
            throw new InvalidDataException("传送落地区范围无效。");
        if (maxAgeMs <= 0) throw new ArgumentOutOfRangeException(nameof(maxAgeMs));
        this.section = section;
        index = Indices.GetValue(section, static s => new Projection(s));
        (speed, tolerance, maxAge) = (maxSpeed, xyTolerance, maxAgeMs);
        Reset();
    }

    internal void Reset()
    {
        LastTrusted = null;
        latestMs = order = -1;
        progress = furthest = 0;
        nextTurn = 0;
        interrupted = false;
    }

    // The first fix after a teleport must be for the teleport itself. Timestamps
    // are monotonic milliseconds. Deliver null for an explicit tracking loss.
    internal NavMatch Observe(int nodeId, Vector2? xy, long sampleMs, long? nowMs = null)
    {
        NavMatch Missing(NavMatchReason reason)
        {
            interrupted = true;
            var state = reason == NavMatchReason.Expired ? NavMatchState.Stale : NavMatchState.Lost;
            return new(section.TeleportNodeId, nodeId, sampleMs, state, true, Reason: reason);
        }
        long now = nowMs ?? sampleMs;
        if (sampleMs < 0 || sampleMs <= latestMs || now < sampleMs)
            return new(section.TeleportNodeId, nodeId, sampleMs, NavMatchState.Stale, true,
                Reason: NavMatchReason.OutOfOrder);
        if (latestMs >= 0 && sampleMs - latestMs > maxAge) interrupted = true;
        latestMs = sampleMs;
        if (now - sampleMs > maxAge) return Missing(NavMatchReason.Expired);
        if (xy is not { } fix || !float.IsFinite(fix.LengthSquared())) return Missing(NavMatchReason.MissingXY);

        if (LastTrusted == null || nodeId == section.TeleportNodeId)
        {
            if (nodeId != section.TeleportNodeId || order >= 0 ||
                (Vector2.Distance(fix, XY(section.Anchor)) > section.VerifiedLandingRadius &&
                 (section.LandingArea.IsDefaultOrEmpty ||
                  !section.LandingArea.Any(d => Vector2.Distance(fix, XY(d.Foot)) <= d.Radius))))
                return Missing(NavMatchReason.UnconfirmedAnchor);
            interrupted = false;
            return LastTrusted = new(section.TeleportNodeId, nodeId, sampleMs, NavMatchState.Matched,
                true, section.Anchor, section.Anchor.Z, section.Anchor.Z, CandidateCount: 1);
        }
        if (!index.Nodes.TryGetValue(nodeId, out var node) || node.Order < order || node.Order > order + 1)
            return Missing(NavMatchReason.NodeOrder);

        // Time rules out unreachable candidates. It never supplies a coordinate.
        double reach = speed * ((sampleMs - LastTrusted.SampleMs) / 1000d);
        double lower = Math.Max(furthest - 2 * tolerance, progress - reach);
        double upper = progress + reach;
        int first = LastTrusted.LegIndex < 0 ? 0 : index.Nodes[LastTrusted.NodeId].First;
        Hit? best = null;
        float low = float.PositiveInfinity, high = float.NegativeInfinity;
        int count = 0;
        bool ambiguous = false, verticalCurrent = false;
        for (int i = index.FirstReachable(first, node.End, lower); i < node.End; i++)
        {
            var e = index.Edges[i];
            if (e.Start > upper) break;
            var delta = XY(e.B - e.A);
            float t = delta == default ? 0 :
                Math.Clamp(Vector2.Dot(fix - XY(e.A), delta) / delta.LengthSquared(), 0, 1);
            // Discard a tessellation endpoint if distance still decreases
            // on the same leg. This keeps the result independent of vertex count.
            if (t == 1 && i + 1 < node.End && index.Edges[i + 1].Leg == e.Leg &&
                Vector2.Dot(fix - XY(e.B), XY(index.Edges[i + 1].B - e.B)) > 0) continue;
            if (t == 0 && delta != default && i > first && index.Edges[i - 1].Leg == e.Leg &&
                Vector2.Dot(fix - XY(e.A), XY(index.Edges[i - 1].A - e.A)) > 0) continue;
            var p = t == 0 ? e.A : t == 1 ? e.B : Vector3.Lerp(e.A, e.B, t);
            float error = Vector2.Distance(XY(p), fix);
            if (error > tolerance) continue;
            bool vertical = delta == default && e.A.Z != e.B.Z;
            double along = e.Start + t * e.Length;
            if (!vertical && (along < lower || along > upper)) continue;
            bool blocked = nextTurn < index.Turns.Length && along > index.Turns[nextTurn];
            var hit = new Hit(e, t, p, along, error, blocked);
            count++;
            low = Math.Min(low, vertical ? Math.Min(e.A.Z, e.B.Z) : p.Z);
            high = Math.Max(high, vertical ? Math.Max(e.A.Z, e.B.Z) : p.Z);
            if (vertical)
            {
                ambiguous = true;
                if (i >= node.First && !blocked) verticalCurrent = true;
            }
            if (best is { } prior)
            {
                // Adjacent edges may give the same joint. Densely tessellated
                // surfaces also have several nearby projections on one branch.
                if (prior.Along != along && (prior.Blocked != blocked ||
                    XY(prior.Point) == XY(p) ||
                    Math.Abs(prior.Along - along) > 2 * tolerance ||
                    prior.Edge.Branch != e.Branch ||
                    section.Legs[prior.Edge.Leg].Motion != section.Legs[e.Leg].Motion))
                    ambiguous = true;
                if (prior.Error < error || prior.Error == error && i < node.First) continue;
            }
            best = hit;
        }
        if (best is not { } selected)
        {
            // Diagnose only within the allowed adjacent nodes. An XY hit outside
            // the speed / backtracking window cannot be used as a new position.
            for (int i = first; i < node.End; ++i)
            {
                var segment = index.Edges[i];
                var delta = XY(segment.B - segment.A);
                float t = delta == default ? 0 :
                    Math.Clamp(Vector2.Dot(fix - XY(segment.A), delta) / delta.LengthSquared(), 0, 1);
                if (Vector2.Distance(Vector2.Lerp(XY(segment.A), XY(segment.B), t), fix) <= tolerance)
                    return Missing(NavMatchReason.OutsideProgressWindow);
            }
            return Missing(NavMatchReason.OutsideLocalProjection);
        }
        if (ambiguous || selected.Blocked || section.Legs[selected.Edge.Leg].NodeId != nodeId)
        {
            // A known vertical leg can have no unique fix anywhere on it.
            // Recognise its node for the next observation, without moving XYZ.
            if (verticalCurrent) order = node.Order;
            interrupted = true;
            return new(section.TeleportNodeId, nodeId, sampleMs, NavMatchState.Pending, true,
                MinZ: low, MaxZ: high, CandidateCount: count, Reason: ambiguous ? NavMatchReason.MultipleCandidates
                    : selected.Blocked ? NavMatchReason.UnconfirmedTurn : NavMatchReason.PreviousNode);
        }
        progress = selected.Along;
        furthest = Math.Max(progress, furthest);
        if (nextTurn < index.Turns.Length && furthest >= index.Turns[nextTurn]) nextTurn++;
        order = node.Order;
        var state = interrupted ? NavMatchState.Recovered : NavMatchState.Matched;
        var edge = selected.Edge;
        LastTrusted = new(section.TeleportNodeId, nodeId, sampleMs, state, interrupted,
            selected.Point, selected.Point.Z, selected.Point.Z, edge.Leg, edge.Index, selected.T,
            edge.Length > 0 ? Vector3.Normalize(edge.B - edge.A) : null, count);
        interrupted = false;
        return LastTrusted;
    }
}
