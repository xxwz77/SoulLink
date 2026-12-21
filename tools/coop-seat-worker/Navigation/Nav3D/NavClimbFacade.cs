using System.Numerics;
using Grip = SoulLink.CoopSeat.NavSurface.GripSpan;

namespace SoulLink.CoopSeat;

internal static partial class NavClimb
{
    // The first contact can be the top edge of a plinth rather than the
    // triangle directly in front of the hands. Derive a connected component
    // on the original vertical section. Shared endpoints and real crossings
    // count. Proximity, matching normals and a similar height do not.
    private sealed class Facade
    {
        private readonly NavSurface map;
        private readonly Vector3 foot;
        private readonly Vector2 dir;
        private readonly List<Grip> near;
        internal readonly HashSet<Grip> Connected = [];
        private double Depth(Vector3 p) => Vector2.Dot(XY(p) - XY(foot), dir);

        internal Facade(NavSurface map, Vector3 foot, Vector2 target, List<Grip> section, NavFace entry)
        {
            this.map = map;
            this.foot = foot;
            dir = Vector2.Normalize(target - XY(foot));
            // A side of the body can contact the base rock even when its
            // centre-plane cut lies just below the feet. Retain it for
            // connectivity, never as a handhold above its actual surface.
            near = section.Where(s => Math.Min(Depth(s.Low), Depth(s.High)) <= map.GripReach + map.GripRadius &&
                Math.Max(Depth(s.Low), Depth(s.High)) > 0 && s.High.Z >= foot.Z - map.GripReach &&
                s.Low.Z <= foot.Z + Capacity * ClimbSpeed / DrainPerSecond + map.GripHeight).Distinct().ToList();
            var first = near.Find(s => s.Face == entry);
            if (first.Face != entry || !map.GripEntry(foot, dir, entry))
                throw new NotSupportedException("首碰面没有进入抓墙剖面。");
            Queue<Grip> queue = new();
            Connected.Add(first);
            queue.Enqueue(first);
            while (queue.TryDequeue(out var s))
                foreach (var next in near)
                {
                    if (Connected.Contains(next) || !Intersects(s, next)) continue;
                    Connected.Add(next);
                    queue.Enqueue(next);
                }
        }

        private bool Intersects(Grip a, Grip b)
        {
            if (a.High.Z < b.Low.Z || b.High.Z < a.Low.Z) return false;
            double ax = Depth(a.Low), bx = Depth(a.High), cx = Depth(b.Low), dx = Depth(b.High);
            if (Math.Max(ax, bx) < Math.Min(cx, dx) || Math.Max(cx, dx) < Math.Min(ax, bx)) return false;
            static double Side(double x, float z, double y, float w, double px, float pz) =>
                (y - x) * (pz - (double)z) - (w - (double)z) * (px - x);
            return Side(ax, a.Low.Z, bx, a.High.Z, cx, b.Low.Z) *
                Side(ax, a.Low.Z, bx, a.High.Z, dx, b.High.Z) <= 0 &&
                Side(cx, b.Low.Z, dx, b.High.Z, ax, a.Low.Z) *
                Side(cx, b.Low.Z, dx, b.High.Z, bx, a.High.Z) <= 0;
        }

        // An exposed rim is a distinct final handhold, never a new wall
        // that can be climbed across a gap. Require a facing edge incident
        // on real support. Landing() checks the actual tread and both sides.
        internal bool Rim(Grip s) => s.FrontPadding > 0 && s.High.Z > s.Low.Z &&
            near.Any(t => t.Support && (t.Low == s.High || t.High == s.High));
        internal IEnumerable<Grip> Tops => Connected.Where(s => s.StaticGrip).Union(near.Where(Rim));

        internal bool CanHold(Grip surface, Vector3 p, bool finalRim = false)
        {
            double d = Depth(p);
            bool ledge = finalRim && p == surface.High && Rim(surface);
            if (!ledge && (!surface.StaticGrip || !Connected.Contains(surface)) || d <= 0 ||
                Vector2.Distance(XY(p), XY(foot)) > map.GripReach + map.GripRadius ||
                p.Z < surface.Low.Z || p.Z > surface.High.Z || At(surface, p.Z) != p) return false;
            return Visible(near, surface, p, Depth);
        }

        internal static bool Visible(IEnumerable<Grip> section, Grip surface, Vector3 p, Func<Vector3,double> depth)
        {
            double d = depth(p);
            foreach (var s in section)
            {
                if (s.Face == surface.Face || p.Z < s.Low.Z || p.Z > s.High.Z) continue;
                double front = s.Low.Z == s.High.Z ? Math.Min(depth(s.Low), depth(s.High)) : depth(At(s, p.Z));
                if (front > 0 && front < d) return false;
            }
            return true;
        }

        // A projecting moulding can force the shoulders away from the face.
        // Only the attached geometry can cause this displacement. It is
        // measured on the original section; no lateral search is performed.
        // The SAT checks below remain authoritative, including at corners.
        internal Vector3 BodyAt(float z)
        {
            // With a hold already acquired, close the remaining distance to
            // the same wall as the arms flex. The first hold must be in reach
            // at the unmodified incoming point, before any such movement.
            double projection = Math.Min(map.GripRadius, .4 * (z - foot.Z));
            foreach (var s in Connected)
            {
                float top = Math.Min(s.High.Z, z + map.GripBodyHeight);
                float bottom = Math.Max(s.Low.Z, foot.Z);
                if (s.FrontPadding == 0 || bottom > top || s.Low.Z == s.High.Z) continue;
                double forward = Math.Min(Depth(At(s, bottom)), Depth(At(s, top)));
                projection = Math.Min(projection, forward - s.FrontPadding - Skin);
            }
            return new(XY(foot) + dir * (float)projection, z);
        }

        internal bool InReach(Vector3 point, Vector3 hand) =>
            Vector2.Distance(XY(point), XY(hand)) <= map.GripReach &&
            hand.Z <= point.Z + map.GripHeight && hand.Z - .55f * map.GripHeight >= point.Z;

        internal NavLeg Pull(int nodeId, Grip edge)
        {
            var lip = edge.High;
            float bent = .55f * map.GripHeight;
            List<(Vector3 Hand, NavFace Face)> holds = [];
            foreach (var s in Connected.Where(x => x.StaticGrip && x.Low.Z < lip.Z))
            {
                float lo = Math.Max(foot.Z + bent, s.Low.Z);
                float hi = Math.Min(lip.Z, s.High.Z);
                if (lo > hi) continue;
                int count = Math.Max(2, (int)Math.Ceiling((hi - lo) * 4 / (map.GripHeight - bent)));
                for (int i = 0; i <= count; i++)
                {
                    var p = At(s, float.Lerp(lo, hi, (float)i / count));
                    if (p.Z == lip.Z && s != edge) continue;
                    if (CanHold(s, p)) holds.Add((p, s.Face));
                }
            }
            bool transfer = !edge.StaticGrip || !Connected.Contains(edge);
            if (transfer && CanHold(edge, lip, true)) holds.Add((lip, edge.Face));
            holds.Sort((a, b) => a.Hand.Z.CompareTo(b.Hand.Z));
            List<Vector3> body = [foot], hands = [];
            List<NavFace> faces = [];
            float endZ = lip.Z - bent;
            var heights = new SortedSet<float> { endZ };
            // At the transfer instant both hands must be in reach without
            // any unheld displacement. Do not advance to the next regular
            // stroke before testing that overlap.
            if (transfer) heights.Add(MathF.BitIncrement(lip.Z - map.GripHeight));
            foreach (var s in Connected)
            {
                if (s.FrontPadding == 0) continue;
                foreach (var z in new[] { s.Low.Z, s.High.Z })
                {
                    float cut = z - map.GripBodyHeight;
                    if (cut > foot.Z && cut < endZ) heights.Add(cut);
                }
            }
            foreach (var height in heights)
            {
                while (body[^1].Z < height)
                {
                    var a = body[^1];
                    var b = BodyAt(Math.Min(height, a.Z + (map.GripHeight - bent) * .5f));
                    int i = holds.FindLastIndex(h => InReach(a, h.Hand) && InReach(b, h.Hand));
                    if (i < 0 || b.Z <= a.Z)
                        throw new NotSupportedException($"无法在 {a} 释放前取得下一个抓点。");
                    hands.Add(holds[i].Hand);
                    faces.Add(holds[i].Face);
                    body.Add(b);
                }
            }
            if (hands.Count == 0 || hands[^1] != lip || transfer && hands[0] == lip)
                throw new NotSupportedException("攀附终点无法抓边。");
            hands.Add(lip);
            return Motion(nodeId, NavMotion.Climb, [.. body], [.. hands], [.. faces], lip, NavGripKind.Alternating);
        }
    }

    private static NavFace GroundContact(NavSurface map, Vector3 foot, Vector2 target)
    {
        map.CheckGround(foot, foot);
        var direction = Vector2.Normalize(target - XY(foot));
        try { map.GripSweep(foot, foot + new Vector3(direction * .04f, 0), true); }
        catch (NavCollisionException hit) { return hit.Hit.Face; }
        throw new NotSupportedException("墙脚没有可复验的首次接触。");
    }

    private static void CheckHolds(NavSurface map, Vector3 foot, Vector2 target, NavFace entry,
        NavLeg leg, NavClimbContact contact, bool grounded = false)
    {
        var section = map.GripSection(foot, target);
        var facade = new Facade(map, foot, target, section, entry);
        if (contact.Walls.Length != leg.Points.Length - 1 || contact.Hands[^1] != contact.Lip ||
            contact.Hands[^2] != contact.Lip)
            throw new InvalidDataException("缺少交替攀爬的最后抓边点。");
        bool atLip = false;
        for (int i = 0; i < contact.Walls.Length; i++)
        {
            var a = leg.Points[i];
            var b = leg.Points[i + 1];
            var hand = contact.Hands[i];
            var s = section.Find(x => x.Face == contact.Walls[i]);
            // Each hand stays still from its acquisition until the other
            // hand can take over. Both arm extension extrema occur at joins.
            if (atLip && hand != contact.Lip ||
                !facade.CanHold(s, hand, i > 0 && hand == contact.Lip) ||
                b != facade.BodyAt(b.Z) || b.Z <= a.Z ||
                !facade.InReach(a, hand) || !facade.InReach(b, hand) ||
                i == contact.Walls.Length - 1 && s.High != contact.Lip)
                throw new InvalidDataException("交替攀爬存在离墙、失去抓点或超出臂展。");
            atLip = hand == contact.Lip;
            map.GripSweep(a, b, grounded && i == 0);
        }
    }

    private static IReadOnlyList<NavLeg> OnFacade(NavSurface map, int nodeId, Vector3 from,
        Vector2 target, List<Grip> section, NavFace entry, float stamina, Exception failure, bool grounded = false,
        Vector2? plungeCenter = null)
    {
        var facade = new Facade(map, from, target, section, entry);
        var dir = Vector2.Normalize(target - XY(from));
        List<NavLeg>? found = null;
        foreach (var s in facade.Tops.Where(s => s.High.Z > from.Z + .55f * map.GripHeight))
        {
            if (!facade.CanHold(s, s.High, true)) continue;
            var lip = s.High;
            List<NavLeg> path = [];
            try
            {
                Vector3 stand;
                Parapet? rail;
                bool suspended = false;
                try { (stand, rail) = Landing(map, lip, dir, section, s.Face); }
                catch (Exception ex) when (Rejected(ex) && facade.Rim(s))
                {
                    var grip = facade.Pull(nodeId, s);
                    var transfer = Transfer(map, nodeId, grip.Points[^1], lip, dir, section);
                    path.Add(grip);
                    path.Add(transfer.Pull);
                    stand = transfer.Pull.Points[^1];
                    rail = transfer.Rail;
                    suspended = true;
                }
                if (!suspended)
                {
                    var pull = facade.Pull(nodeId, s);
                    path.Add(pull);
                    float top = map.GripCrest(pull.Points[^1], lip, stand) + Skin;
                    path.Add(Motion(nodeId, NavMotion.Vault,
                        [pull.Points[^1], new(XY(pull.Points[^1]), top), new(XY(stand), top), stand],
                        [lip, lip, lip, lip], [s.Face], lip));
                }
                if (rail is { } r)
                {
                    float up = r.Front.High.Z + Skin;
                    path.Add(Motion(nodeId, NavMotion.Vault, suspended ?
                        [stand, new(XY(stand), up), new(XY(r.Front.High), up), new(XY(r.Exit), up), r.Exit] :
                        [stand, new(XY(stand), up), new(XY(r.Exit), up), r.Exit], suspended ?
                        [r.Front.High, r.Front.High, r.Front.High, r.Back.High, r.Back.High] :
                        [r.Front.High, r.Front.High, r.Back.High, r.Back.High],
                        [r.Front.Face, r.Back.Face], r.Front.High, NavGripKind.Parapet));
                    stand = r.Exit;
                }
                Finish(map, nodeId, from, target, path, grounded ? null : entry, stamina, plungeCenter);
            }
            catch (Exception ex) when (Rejected(ex))
            {
                if (path.Count > 0) failure.Data["NavFacadeAttempt"] = ex.Message;
                continue;
            }
            if (found != null) throw new NotSupportedException("组合墙存在多个可到达的顶部平台。");
            found = path;
        }
        return found ?? throw failure;
    }
}
