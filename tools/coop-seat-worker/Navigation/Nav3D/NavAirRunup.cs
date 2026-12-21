using System.Numerics;

namespace SoulLink.CoopSeat;

internal static partial class NavAir
{
    private sealed partial class Flight
    {
        // The input timer continues while the controller is pressed against
        // a surface. Contact can shorten progress but cannot advance the
        // original jump pulse, carry the foot through a face or raise it.
        private void RunUp(float seconds)
        {
            var origin = foot;
            float distance = seconds * Profile.HorizontalSpeed;
            var target = XY(origin) + heading * distance;
            try { Walk(target); }
            catch (NavCollisionException impact) when (foot == origin)
            {
                // A failed step can report a collision at its upper plant.
                // Re-sweep the incoming stance without a step to locate the
                // earlier wall that actually blocks the run-up. A missing
                // ground segment cannot supply a contact.
                var hit = impact.Hit;
                try { map.Trace(origin, target); }
                catch (NavCollisionException earlier)
                {
                    if (Vector2.Dot(XY(earlier.Hit.FootAtContact) - XY(hit.FootAtContact), heading) < 0)
                        hit = earlier.Hit;
                }
                catch (Exception e) when (e is NotSupportedException or InvalidDataException) { }
                var delta = XY(hit.FootAtContact) - XY(origin);
                float along = Vector2.Dot(delta, heading);
                if (along < 0 || along > distance + .001f ||
                    Vector2.Distance(delta, heading * along) > .002f) throw;
                // Leave the same small sweep margin as the air contact.
                // Even this shortened chord needs a continuous stance.
                float forward = Math.Max(0, along - .015f);
                if (forward > 0) Walk(XY(origin) + heading * forward);
                if (Math.Abs(hit.FootAtContact.Z - foot.Z) > .035f) throw;
                map.CheckGround(foot, foot);
                double heldSeconds = seconds - forward / Profile.HorizontalSpeed;
                legs.Add(new(id, NavMotion.Wait, [foot, foot])
                {
                    DurationMs = (int)Math.Round(heldSeconds * 1000),
                    Uncertainty = "助跑受阻，按原输入时钟在首次接触前停步，接触反应尚未标定。",
                    Air = new(default, default, heldSeconds, remaining, NavContact.Ground, NavContact.Ground,
                        NavSpaceEffect.None, "runup-contact") { Wall = hit.Face }
                });
            }
        }
    }
}
