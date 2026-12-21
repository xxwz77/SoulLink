using System.Numerics;

namespace SoulLink.CoopSeat;

internal sealed partial class NavSurface
{
    // The first feature met by a vertical cylinder can be a triangle edge
    // or vertex. Project only the portion within the actual body height.
    // A side normal cannot be inferred from a roof or a sole contact.
    internal bool SlideVelocity(NavFace face, Vector3 hit, Vector3 skin, Vector3 inbound, out Vector3 result)
    {
        result = default;
        if (!(inbound.Z > 0)) return false;
        var a = face.A - hit;
        var b = face.B - hit;
        var c = face.C - hit;
        Vector2 near = default;
        float best = float.PositiveInfinity;
        void Edge(Vector3 p, Vector3 q)
        {
            if (p.Z > q.Z) (p, q) = (q, p);
            if (q.Z < 0 || p.Z > height) return;
            var edge = q - p;
            var start = p.Z >= 0 ? p : p - edge * (p.Z / edge.Z);
            var end = q.Z <= height ? q : q - edge * ((q.Z - height) / edge.Z);
            Vector2 x = new(start.X, start.Y), y = new(end.X, end.Y);
            var d = y - x;
            var r = d == default ? x : x + d * Math.Clamp(-Vector2.Dot(x, d) / d.LengthSquared(), 0, 1);
            if (r.LengthSquared() < best) (near, best) = (r, r.LengthSquared());
        }
        Edge(a, b); Edge(b, c); Edge(c, a);
        float side = best;
        // Account for the horizontal edges created by clipping at the sole.
        if (a.Z < 0 || b.Z < 0 || c.Z < 0)
        {
            var low = a; var mid = b; var high = c;
            if (low.Z > mid.Z) (low, mid) = (mid, low);
            if (mid.Z > high.Z) (mid, high) = (high, mid);
            if (low.Z > mid.Z) (low, mid) = (mid, low);
            if (high.Z < 0) return false;
            static Vector3 Zero(Vector3 p, Vector3 q) =>
                new(Vector2.Lerp(new(p.X, p.Y), new(q.X, q.Y), -p.Z / (q.Z - p.Z)), 0);
            Edge(Zero(low, high), mid.Z >= 0 ? Zero(low, mid) : Zero(mid, high));
        }
        if (!(Math.Abs(MathF.Sqrt(best) - halfWidth) < .002f)) return false;
        Vector2 v = new(inbound.X, inbound.Y);
        float toward = Vector2.Dot(near, v);
        if (!(toward > 0)) return false;
        var normal = Vector3.Cross(b - a, c - a);
        if (best < side && normal.Z != 0)
        {
            // The sole met a receding ramp. Retain the original heading,
            // limiting its speed to the ramp's average retreat up to the
            // lip. A concave ballistic arc stays above this secant. Full
            // sweeps still have to clear the lip and all other features.
            float rise = Math.Max(a.Z, Math.Max(b.Z, c.Z)) + (hit.Z - skin.Z);
            float speed2 = inbound.Z * inbound.Z - 2 * NavAirProfile.Diagnostic.Gravity * rise;
            float rate = -(normal.X * v.X + normal.Y * v.Y) / normal.Z;
            if (!(rise > 0 && speed2 > 0 && float.IsFinite(rate) && rate > inbound.Z)) return false;
            float scale = (inbound.Z + MathF.Sqrt(speed2)) / (2 * rate);
            result = new(v * scale, inbound.Z);
            return true;
        }
        var tangent = v - near * (toward / best);
        if (tangent.LengthSquared() < .01f || tangent.LengthSquared() >= v.LengthSquared()) return false;
        result = new(tangent, inbound.Z);
        return true;
    }
}

internal static partial class NavAir
{
    private sealed partial class Flight
    {
        // Consume the normal component at the solver's original contact skin.
        // No additional key, lateral choice, lift or horizontal re-acceleration.
        // Follow the single outgoing tangent until release and real support.
        private bool Slide(Vector2 target, Vector2 authored, bool fly, double tick, ref double elapsed)
        {
            if (firstWall is not { } barrier || legs[^1].Air is not { Wall: { } face } prior ||
                Math.Abs(Vector2.Distance(XY(foot), XY(barrier.Hit.FootAtContact)) - .015f) > .002f ||
                !map.SlideVelocity(face, barrier.Hit.FootAtContact, foot, velocity, out var tangent))
                return false;
            // A jump can meet a climbable wall obliquely. Follow the
            // executor's wall-contact branch before treating the same
            // impact as a glancing slide. An incomplete pull never wins.
            if (!fly)
            {
                float stamina = (float)(240 * remaining / Profile.GlideSeconds);
                try
                {
                    var grip = NavClimb.BuildAttached(map, id, foot, target, face, stamina);
                    NavClimb.CheckAttached(map, id, foot, target, face, stamina, grip);
                    preparedGrip = grip;
                    return false;
                }
                catch (Exception e) when (e is NavCollisionException or InvalidDataException or NotSupportedException) { }
            }
            int count = legs.Count;
            var last = legs[^1];
            var start = foot;
            var before = velocity;
            try
            {
                var departure = legs.Last(l => l.Air?.Space == NavSpaceEffect.Jump).Points[0];
                legs[^1] = last with { Air = prior with { Exit = NavContact.Air } };
                legs.Add(new(id, NavMotion.Interact, [foot, foot])
                {
                    DurationMs = 0, Uncertainty = "斜擦接触的切向速度与脱离时机尚未实测校准。",
                    Air = new(velocity, tangent, 0, remaining, NavContact.Air, NavContact.Air,
                        NavSpaceEffect.None, "slope-contact") { Wall = face, SideContact = barrier.Hit.FootAtContact }
                });
                contact = NavContact.Air;
                firstWall = null;
                velocity = tangent;
                double time = elapsed;
                for (int i = 0; i < 12; i++)
                {
                    double duration = (Math.Floor(time / tick + 1e-6) + 1) * tick - time;
                    var end = XY(foot) + XY(velocity) * (float)duration;
                    time += Advance(duration, end, Profile.Gravity, NavMotion.Jump, "slope-slide", departure: departure);
                    if (Vector2.Dot(target - XY(foot), heading) < 0)
                        throw new NotSupportedException("斜擦后越过原目标。");
                    if (contact == NavContact.Ground)
                    {
                        elapsed = time;
                        return true;
                    }
                    if (velocity.Z <= 0 && (fly || Vector2.Distance(XY(foot), authored) > 3.6f) &&
                        map.CanOpenAt(foot, Profile.OpeningClearance))
                        throw new NotSupportedException("斜擦后开翼转向尚未确认。");
                }
                throw new NotSupportedException("斜擦后未能确认落点。");
            }
            catch (Exception e) when (e is NavCollisionException or InvalidDataException or NotSupportedException)
            {
                barrier.Data["NavAirSlide"] = $"从 {start} 以 {tangent} 沿切线滑移至 {foot}。{e.Message} {(e as NavCollisionException)?.Hit.Face}";
                legs.RemoveRange(count, legs.Count - count);
                legs[^1] = last;
                foot = start;
                velocity = before;
                firstWall = barrier;
                contact = NavContact.Climb;
                return false;
            }
        }
    }
}
