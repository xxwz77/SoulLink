using System.Numerics;
using System.Text.Json;
using static SoulLink.CoopSeat.NavCompiler;

namespace SoulLink.CoopSeat;

// Alternative interpretations of sparse authored endpoints, for offline
// diagnosis only. No steering waypoint is added. A transition always goes
// straight from the previous physical contact to the next arrival gate.
// Unlike an isolated probe, every prefix must be reachable from the spawn.
internal static class NavApproach
{
    internal sealed record Segment(int First, int Last, Vector2? Contact, NavLeg[] Legs, Vector2? FirstContact = null,
        bool TransitTrial = false);
    internal sealed record Result(int Teleport, int? BlockedAt, int Alternatives, bool Limited,
        Segment[] Chain, string? Reason, NavCollision? Collision)
    {
        // This is a partial movement, not an arrival or a new BGI target.
        public NavLeg[] Unfinished { get; init; } = [];
    }
    private sealed record State(State? Parent, Segment? Segment, Vector3 Foot, double Error);
    private const int MaxStates = 24, MaxTrials = 49_152;
    // Partition arrival disks in body units. The first pass over a pair of
    // gates spends more samples on distinct takeoffs than on the same arc.
    private static IEnumerable<(Vector2? Last, Vector2? First)> Rings(SeatWaypoint node,
        Vector2 prior, float radiusOfBody, bool boundaryOnly)
    {
        var goal = Target(node);
        if (prior == goal) yield break;
        var axis = Vector2.Normalize(goal - prior);
        var side = new Vector2(-axis.Y, axis.X);
        int shells = (int)Math.Ceiling(Radius(node) / radiusOfBody);
        for (int j = shells; j >= (boundaryOnly ? shells : 1); j--)
        {
            float radius = (Radius(node) - .001f) * j / shells;
            float pitch = radiusOfBody * (boundaryOnly ? 2 : 1) / 3;
            int intervals = Math.Max(2, (int)Math.Round(Math.PI * radius / pitch));
            for (int k = 1; k < intervals; k++)
            {
                var (s, c) = MathF.SinCos(MathF.PI * (k / (float)intervals - .5f));
                yield return (goal + radius * (side * s - axis * c), null);
            }
        }
    }

    internal static bool Plain(SeatWaypoint n) => n.Type is "path" or "target" &&
        n.Mode is "walk" or "run" or "dash" && n.Curve == null && n.Corridor == null &&
        !n.DirectGlide && n.TravelInterrupt == null && n.Action is "" or "combat_script" or "log_output";

    private static bool MaySample(SeatWaypoint n) => Plain(n) ||
        n is { Mode: "climb" or "jump" or "fly", Type: "path" or "target", Curve: null, Corridor: null,
            DirectGlide: false, TravelInterrupt: null, Action: "" or "combat_script" or "stop_flying" };

    // SeatNavigation: non-rolling path radius 1.35, GroundTarget.Radius .8.
    // Only the incoming half of the gate is considered. A stationary repeat
    // may not consume a second movement inside the same gate.
    // MoveNodeAsync enters GroundTarget.ShouldSettle only for these modes.
    // A climb ending with a script still uses the normal non-rolling gate.
    private static float Radius(SeatWaypoint node) =>
        node is { Type: "target", Mode: "walk" or "run" or "dash" } ? .8f : 1.35f;

    private static IEnumerable<(Vector2? Last, Vector2? First)> Samples(SeatWaypoint[] group, Vector2 prior,
        Vector2 from, int pass, IEnumerable<Segment> seeds)
    {
        var last = group[^1];
        var incoming = group.Length > 1 ? Target(group[^2]) : prior;
        var starts = group.Length > 1 ? incoming : from;
        if (pass == 2)
        {
            // Refine a successful entry if a subsequent leg cannot leave it.
            // Never perturb an operation with a fixed endpoint.
            foreach (var seed in seeds.DistinctBy(s => (s.FirstContact, s.Contact)).Take(8))
            {
                if (group.Length > 1)
                {
                    foreach (var p in Contacts(last, incoming, starts, false))
                        yield return (p, seed.FirstContact);
                }
                else if (MaySample(last) && Target(last) != incoming)
                {
                    var centre = seed.Contact ?? Target(last);
                    foreach (var radius in new[] { .025f, .05f, .10f })
                    for (int i = 0; i < 12; i++)
                    {
                        var (s,c) = MathF.SinCos(i * MathF.PI / 6);
                        var p = centre + radius * new Vector2(c,s);
                        if (Vector2.Distance(p, Target(last)) <= Radius(last) &&
                            Vector2.Dot(Target(last) - incoming, p - Target(last)) <= 0)
                            yield return (p, null);
                    }
                }
            }
            if (group.Length == 1 && MaySample(last))
                foreach (var p in Contacts(last, incoming, starts, true))
                    yield return (p, null);
            yield break;
        }
        foreach (var p in Contacts(last, incoming, starts, pass == 1))
            yield return (p, null);
        if (group.Length > 1 && group[0].Type == "path" && MaySample(group[0]))
            foreach (var p in Contacts(group[0], prior, from, pass == 1))
                if (p.HasValue) yield return (null, p);
    }

    private static IEnumerable<Vector2?> Contacts(SeatWaypoint node, Vector2 prior, Vector2 from, bool refine)
    {
        var goal = Target(node);
        if (!MaySample(node)) { if (!refine) yield return null; yield break; }
        var delta = goal - prior;
        if (delta == default)
        {
            if (!refine) yield return from;
            yield break;
        }
        if (!refine) yield return null;
        float radius = Radius(node);
        if (delta.Length() <= radius || Vector2.Distance(from, prior) > 1.35f) yield break;
        var forward = Vector2.Normalize(delta);
        var left = new Vector2(-forward.Y, forward.X);
        // Resolve the contact arc, including the outer approach boundary.
        // A later takeoff may only be possible near the edge of this gate.
        if (refine && Plain(node))
        {
            foreach (float fraction in new[] { .999f, .875f, .75f })
            for (int k = -15; k <= 15; k++)
            {
                var (s,c) = MathF.SinCos(k * MathF.PI / 30);
                yield return goal + (left * s - forward * c) * (radius * fraction);
            }
        }
        if (refine && node.Mode is "jump" or "climb" or "fly")
        {
            // A narrow lip or first handhold can disappear between neighbouring
            // approaches. Sample concentric half circles, with arc spacing in
            // metres, working inwards from just inside the arrival boundary.
            for (float r = radius - .025f; r > .05f; r -= .10f)
            {
                const int sectorCount = 15;
                int steps = sectorCount * (int)MathF.Ceiling(MathF.PI * r / (2 * sectorCount * .035f));
                for (int k = -steps + 1; k < steps; k++)
                {
                    var (s, c) = MathF.SinCos(k * MathF.PI / (2 * steps));
                    yield return goal + (left * s - forward * c) * r;
                }
            }
            yield break;
        }
        if (refine)
        {
            // Refine the angular gaps without repeating thousands of long
            // identical terrain sweeps on each incoming ground hypothesis.
            foreach (float fraction in new[] { .125f, .375f, .625f, .875f, .98f })
            for (int k = -12; k <= 12; k++)
            {
                if (k % 6 == 0 && fraction == .98f) continue;
                var (s, c) = MathF.SinCos(k * MathF.PI / 24);
                yield return goal + (left * s - forward * c) * (fraction * radius);
            }
            yield break;
        }
        // Samples are only hypotheses. Finer sampling can change diagnostic
        // coverage but cannot expand the executor's arrival or support rules.
        foreach (float fraction in new[] { .25f, .5f, .75f, .98f })
        foreach (float angle in new[] { 0f, 45f, -45f, 85f, -85f })
        {
            var (s, c) = MathF.SinCos(angle * MathF.PI / 180);
            yield return goal + (left * s - forward * c) * (fraction * radius);
        }
    }

    private static void Gate(SeatWaypoint[] group, Vector2 prior, Vector3 start, Vector2? hit, NavLeg[] legs,
        Vector2? firstContact = null)
    {
        if (firstContact.HasValue)
        {
            if (group.Length < 2 || group[0].Type != "path" || group[0].Mode != "fly")
                throw new InvalidDataException("只有连续飞行能在首个原目标内接续。");
            Gate([group[0]], prior, start, firstContact, legs);
        }
        var n = group[^1];
        if (group.Length > 1)
        {
            prior = Target(group[^2]);
            start = legs.FirstOrDefault(l => l.NodeId == n.Id)?.Points[0] ??
                throw new InvalidDataException("缺少连续空中动作的末段入口。");
        }
        if (!MaySample(n))
        {
            if (hit.HasValue) throw new InvalidDataException("原约束不允许改用到达范围。");
            return;
        }
        Vector2 goal = Target(n), from = Horizontal(start), p = hit ?? goal;
        if (!float.IsFinite(p.LengthSquared()) || Vector2.Distance(p, goal) > Radius(n) ||
            Vector2.Dot(goal - prior, p - goal) > 0 || goal == prior && p != from ||
            hit.HasValue && (Vector2.Distance(from, prior) > 1.35f ||
                goal != prior && Vector2.Dot(p - from, goal - prior) <= 0))
            throw new InvalidDataException("超出原节点来向、停步范围或同点等待发生移动。");
    }

    internal static Result[] Inspect(SeatWaypoint[] nodes, NavRoute route, NavSurface map)
    {
        List<Result> results = [];
        int first = 0;
        foreach (var section in route.Sections)
        {
            int end = first + 1;
            while (end < nodes.Length && nodes[end].Type != "teleport") end++;
            if (section.Geometry != null && section.Failure != null &&
                section.Failure.NodeId != section.TeleportNodeId &&
                (section.Diagnostic == null || section.DiagnosticBreak != null))
                results.Add(Expand(nodes, first, end, section.Geometry.Anchor, map));
            first = end;
        }
        return [.. results];
    }

    private static Result Expand(SeatWaypoint[] nodes, int first, int end, Vector3 anchor, NavSurface map)
    {
        List<State> states = [new(null, null, anchor, 0)];
        var history = new Stack<(int At, Vector2 Prior, List<State> Frontier)>();
        var expanded = new HashSet<int>();
        var coupled = new HashSet<int>();
        var seeds = new Dictionary<int, List<State>>();
        var prior = Horizontal(anchor);
        bool limited = false;
        // A difficult entrance cannot consume the samples for a later,
        // unrelated obstruction. The reopen/paired sets bound retries.
        int trials;
        int i = first + 1;
        int width = MaxStates;
        Exception? failure = null;
        while (i < end)
        {
            trials = 0;
            var n = nodes[i];
            int after = GroupEnd(nodes, i, end);
            var group = nodes[i..after];
            var next = after < end ? nodes[after] : null;
            List<State> candidates = [];
            failure = null;
            bool reopen = expanded.Contains(i);
            // Prefer ordinary footing. When the following transition fails,
            // refine the actual contact hypothesis that reached this goal.
            bool joint = coupled.Contains(i);
            bool launch = history.TryPeek(out var previous) && coupled.Contains(previous.At);
            int[] passes = joint ? [0, 3, 6, 7] : reopen ? seeds[i].Any(s => s.Segment!.TransitTrial) ? [0, 2, 5] : [0, 2]
                : launch ? [0, 8, 1]
                : Plain(n) ? [0, 3, 1, 4] : [0, 1];
            foreach (int pass in passes)
            {
                if (!joint && !reopen && candidates.Count != 0) break;
                if (!joint && reopen && pass == 0)
                {
                    candidates.AddRange(seeds[i]);
                    continue;
                }
                // Interleave incoming states on a truncated pass.
                int room = MaxTrials - trials;
                var queues = states.Select((state, rank) =>
                {
                    var origin = nodes[i - 1].Type == "orientation" ? Horizontal(state.Foot) : prior;
                    var contacts = pass >= 6 ? Rings(group[^1], group.Length == 1 ? origin : Target(group[^2]),
                        map.GripRadius, pass == 8) : Samples(group, origin, Horizontal(state.Foot), pass % 3,
                        reopen && !joint ? seeds[i].Where(s => ReferenceEquals(s.Parent,state)).Select(s => s.Segment!) : []);
                    return contacts
                        .Distinct().Select(p => (state, origin, hit: p.Last, firstHit: p.First))
                        .Take(room / states.Count + (rank < room % states.Count ? 1 : 0) + 1).ToArray();
                }).ToArray();
                var tasks = queues.SelectMany((q, rank) =>
                    q.Take(room / states.Count + (rank < room % states.Count ? 1 : 0))).ToArray();
                limited |= tasks.Length < queues.Sum(q => q.Length);
                // Never let the worker completion order pick a route. Keep the
                // first failed centre and rank legal contacts in input order.
                var results = new (State? Candidate, Exception? Failure)[tasks.Length];
                Parallel.For(0, tasks.Length, new ParallelOptions
                    { MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount) }, index =>
                    {
                        var (state, origin, hit, firstHit) = tasks[index];
                        try
                        {
                            bool transit = pass is 3 or 4 or 5 or 7;
                            var test = transit ? map.TransitTrial : map;
                            var legs = BuildGroup(test, group, next, state.Foot, contact: hit, firstContact: firstHit);
                            Gate(group, origin, state.Foot, hit, legs, firstHit);
                            if (transit) CheckTransit(map, group, state.Foot, legs);
                            NavVerifier.CheckGroup(test, state.Foot, group, next, legs, hit, firstHit);
                            var step = new Segment(n.Id, group[^1].Id, hit, legs, firstHit, transit);
                            results[index].Candidate = new(state, step, legs[^1].Points[^1],
                                state.Error + (hit is { } p ? Vector2.DistanceSquared(p, Target(group[^1])) : 0)
                                + (firstHit is { } head ? Vector2.DistanceSquared(head, Target(n)) : 0));
                        }
                        catch (Exception e) when (IsBreak(e)) { results[index].Failure = e; }
                    });
                trials += tasks.Length;
                foreach (var item in results)
                {
                    if (item.Candidate != null) candidates.Add(item.Candidate);
                    else failure ??= item.Failure;
                }
                if (trials >= MaxTrials) break;
            }
            if (Environment.GetEnvironmentVariable("NAV3D_TRACE") == "1")
                Console.Error.WriteLine($"node {n.Id} from {states.Count}: {candidates.Count} candidates, {trials} trials. {failure?.Message}");
            if (trials >= MaxTrials && candidates.Count == 0)
            {
                limited = true;
                failure = new NotSupportedException("到达区间候选预算耗尽。");
                break;
            }
            if (candidates.Count == 0)
            {
                // A centre that was clear on entry can be blocked on departure.
                // Re-open the corresponding gate, including repeated waits at
                // that same target, and recompile every following operation.
                var priorGates = history.Where(h => MaySample(nodes[h.At]) && Target(nodes[h.At]) != h.Prior)
                    .Take(2).ToArray();
                if (priorGates.Length == 0) break;
                var retry = priorGates[0];
                // A long run-up can have many departure angles even when
                // just one landing survived the previous gate. Re-evaluate
                // both ends, and replay stationary inputs between them.
                if (AirbornePlan(n) && priorGates.Length == 2 && Plain(nodes[retry.At]) &&
                    retry.Frontier.Count < MaxStates && !expanded.Contains(priorGates[1].At) &&
                    history.TakeWhile(h => h.At != priorGates[1].At).All(h =>
                        h.At == retry.At || MaySample(nodes[h.At]) && Target(nodes[h.At]) == h.Prior))
                {
                    coupled.Add(retry.At);
                    expanded.Add(retry.At);
                    retry = priorGates[1];
                }
                else if (expanded.Contains(retry.At) || history.TakeWhile(h => h.At != retry.At)
                    .Any(h => Target(nodes[h.At]) != Target(nodes[retry.At]))) break;
                while (history.Pop().At != retry.At) { }
                expanded.Add(retry.At);
                (i, prior, states) = retry;
                continue;
            }
            // Keep competing heights. Merging identical foot positions is
            // diagnostic only; it does not assert identical motion history.
            var ranked = candidates.OrderBy(s => s.Error).DistinctBy(s => s.Foot).ToArray();
            // A gate that was reopened because its exit failed deserves
            // the remaining sampling budget. Retain each additional
            // distinct arrival through stationary repeats; otherwise a
            // wait immediately discards the newly recovered alternatives.
            if (Target(group[^1]) != prior) width = MaxStates;
            if (reopen && ranked.Length > MaxStates)
            {
                int departure = after;
                while (departure < end && MaySample(nodes[departure]) &&
                    Target(nodes[departure]) == Target(group[^1])) departure++;
                if (departure < end && Plain(nodes[departure]) && !coupled.Contains(departure))
                {
                    var goal = Target(group[^1]);
                    int cost = departure - after;
                    foreach (int pass in new[] { 0, 1 })
                        cost += 2 * Samples([nodes[departure]], goal, goal, pass, []).Count();
                    width = Math.Max(MaxStates, MaxTrials / Math.Max(1, cost));
                }
            }
            if (joint) width = Math.Max(MaxStates, Math.Min(256, (MaxTrials - trials) / 60));
            limited |= ranked.Length > width;
            history.Push((i, prior, states));
            seeds[i] = candidates;
            states = Diverse(ranked, width);
            if (Environment.GetEnvironmentVariable("NAV3D_CONTACTS") == "1")
                foreach (var state in states) Console.Error.WriteLine($"contact {n.Id} {state.Foot}");
            if (n.Type != "orientation") prior = Target(group[^1]);
            i = after;
        }
        var chosen = states[0];
        NavLeg[] unfinished = [];
        if (i < end && nodes[i].Type == "path" && Plain(nodes[i]))
        {
            // Use only the authored centre bearing. Prefer the furthest
            // reproducible approach. It never enters the set of successors.
            double remaining = double.PositiveInfinity;
            foreach (var state in states)
            {
                var prefix = BeforeContact(map,nodes[i],state.Foot,out var hit);
                if (prefix.Length == 0 || hit == null) continue;
                double gap = Vector2.Distance(Target(nodes[i]), Horizontal(prefix[^1].Points[^1]));
                if (gap >= remaining) continue;
                remaining = gap;
                unfinished = prefix;
                failure = hit;
                chosen = state;
            }
        }
        List<Segment> path = [];
        for (var at = chosen; at.Segment != null; at = at.Parent!) path.Add(at.Segment);
        path.Reverse();
        var saved = JsonSerializer.Deserialize<Segment[]>(JsonSerializer.SerializeToUtf8Bytes(path, NavOffline.Json),
            NavOffline.Json)!;
        Check(saved, nodes, first, end, i, anchor, map);
        if (i == end) failure = null;
        return new(nodes[first].Id, failure?.Data["NavAirNodeId"] is int id ? id : i < end ? nodes[i].Id : null,
            states.Count, limited, saved,
            failure?.Message, (failure as NavCollisionException)?.Hit) { Unfinished = unfinished };
    }

    // Check the original failed movement first. On an unbraked ground
    // approach, verify how far the same input can be replayed safely.
    // No script, turn, landing at an invented height or lateral steering.
    internal static NavLeg[] BeforeContact(NavSurface map, SeatWaypoint node, Vector3 foot,
        out NavCollisionException? hit)
    {
        hit = null;
        if (node.Type != "path" || !Plain(node)) return [];
        var end = Target(node);
        var start = Horizontal(foot);
        var line = end - start;
        if (line.LengthSquared() == 0) return [];
        try { NavFall.Build(map, node.Id, foot, end, node.Mode); return []; }
        catch (NavCollisionException e) { hit = e; }
        catch (Exception e) when (IsBreak(e)) { return []; }
        var dir = Vector2.Normalize(line);
        double distance = Vector2.Dot(Horizontal(hit.Hit.FootAtContact) - start, dir);
        if (!(distance > 0 && distance < line.Length())) return [];
        foreach (float back in new[] { .005f, .02f, .05f, .1f, .2f, .4f, .8f })
        {
            if (distance <= back) break;
            var stop = start + dir * (float)(distance - back);
            try
            {
                var trial = NavFall.Build(map, node.Id, foot, stop, node.Mode);
                var saved = JsonSerializer.Deserialize<NavLeg[]>(
                    JsonSerializer.SerializeToUtf8Bytes(trial, NavOffline.Json), NavOffline.Json)!;
                NavFall.Check(map, node.Id, foot, stop, node.Mode, saved);
                foreach (var p in saved.SelectMany(l => l.Points))
                {
                    var delta = Horizontal(p)-start;
                    if (Math.Abs(dir.X*delta.Y - dir.Y*delta.X) > .001f ||
                        Vector2.Dot(dir,delta) > distance) throw new InvalidDataException("未完成段偏离原投影。");
                }
                return saved;
            }
            catch (Exception e) when (IsBreak(e)) { }
        }
        return [];
    }

    // Sample the entire admissible arrival region, rather than spending the
    // whole beam on near-identical centre hits. No interpolation between
    // candidates is admissible, every selected state has its own predecessor.
    private static List<State> Diverse(State[] ranked, int width)
    {
        if (ranked.Length <= width) return [.. ranked];
        List<State> keep = [ranked[0]];
        var distance = Enumerable.Repeat(float.PositiveInfinity, ranked.Length).ToArray();
        while (keep.Count < width)
        {
            int far = 0;
            for (int j = 0; j < ranked.Length; j++)
            {
                distance[j] = Math.Min(distance[j], Vector3.DistanceSquared(keep[^1].Foot, ranked[j].Foot));
                if (distance[j] > distance[far]) far = j;
            }
            keep.Add(ranked[far]);
        }
        return keep.OrderBy(s => s.Error).ToList();
    }

    // Test continuous contact only. A steep incline does not license an
    // anchor, rest, launch, landing, action or step plant on that incline.
    private static void CheckTransit(NavSurface map, SeatWaypoint[] group, Vector3 foot, NavLeg[] legs)
    {
        if (group.Length != 1 || !Plain(group[0]) || legs.Length == 0)
            throw new InvalidDataException("坡面接触试算仅限连续地面移动。");
        map.CheckGround(foot, foot);
        foreach (var leg in legs)
        {
            var end = leg.Points[^1];
            if (leg.Motion == NavMotion.Fall && leg.Air?.Exit == NavContact.Air) continue;
            map.CheckGround(end, end);
        }
    }

    internal static void Check(Segment[] path, SeatWaypoint[] nodes, int first, int end, int stop,
        Vector3 anchor, NavSurface map)
    {
        var foot = anchor;
        var prior = Horizontal(anchor);
        int i = first + 1;
        foreach (var s in path)
        {
            if (i >= stop || nodes[i].Id != s.First) throw new InvalidDataException("到达候选跳过原节点。");
            int after = GroupEnd(nodes, i, end);
            if (after > stop || nodes[after - 1].Id != s.Last) throw new InvalidDataException("到达候选截断动作。");
            var origin = nodes[i - 1].Type == "orientation" ? Horizontal(foot) : prior;
            Gate(nodes[i..after], origin, foot, s.Contact, s.Legs, s.FirstContact);
            if (s.TransitTrial) CheckTransit(map, nodes[i..after], foot, s.Legs);
            NavVerifier.CheckGroup(s.TransitTrial ? map.TransitTrial : map, foot, nodes[i..after],
                after < end ? nodes[after] : null, s.Legs, s.Contact, s.FirstContact);
            foot = s.Legs[^1].Points[^1];
            if (nodes[i].Type != "orientation") prior = Target(nodes[after - 1]);
            i = after;
        }
        if (i != stop) throw new InvalidDataException("未覆盖全部声明的到达候选。");
    }
}
