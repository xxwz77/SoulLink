namespace SoulLink.CoopSeat;

// A reviewed, monotonic portion of a route. No frames, timers or worker state.
internal sealed partial class PotLane(int id, WorldPoint start, WorldPoint end, bool alongY,
    double lookAhead, double width, (double S, double Lateral)[] knots)
{
    private readonly int _id = id;
    private readonly WorldPoint _start = start, _end = end;
    private readonly int _sign = Math.Sign(alongY ? end.Y - start.Y : end.X - start.X);

    internal static PotLane? Find(int id, WorldPoint? from, WorldPoint to)
    {
        if (from is not WorldPoint prev) return null;
        foreach (var lane in Lanes)
            if (lane._id == id && lane._start.DistanceTo(prev) < .1 && lane._end.DistanceTo(to) < .1)
                return lane;
        return null;
    }

    // Only open stretches from the reviewed captures. Keep the corner after
    // the door and the south edge of the lamp. No smoothing at a rail or jump.
    internal PotLane OpenRoad() => _id switch
    {
        34 => new(_id,_start,_end,true,5,width,[knots[0],(8,2666.4),knots[^1]]),
        21 => new(_id,_start,_end,true,7,width,[knots[0],knots[4],knots[6],knots[^1]]),
        13 => new(_id,_start,_end,true,10,width,[knots[0],knots[^1]]),
        27 => new(_id,_start,_end,true,13,width,[knots[0],knots[2],knots[^1]]),
        8 when _start.X > 2900 => new(_id,_start,_end,true,10,width,[knots[0],(18,2989.1),knots[^1]]),
        9 => new(_id,_start,_end,false,14,width,[knots[0],knots[^1]]),
        _ => this
    };

    internal IEnumerable<WorldPoint> Guides()
    {
        foreach (var (s,lateral) in knots)
            yield return alongY ? new(lateral,_start.Y + _sign*s) : new(_start.X + _sign*s,lateral);
    }

    private double Interpolate(double s)
    {
        if (s <= 0) return knots[0].Lateral;
        for (int i = 1; i < knots.Length; ++i)
        {
            var right = knots[i];
            if (s > right.S) continue;
            var left = knots[i - 1];
            return left.Lateral + (s - left.S) * (right.Lateral - left.Lateral) / (right.S - left.S);
        }
        return knots[^1].Lateral;
    }

    // Knots are steering references only. They never request stops, arrival or actions.
    internal WorldPoint Aim(WorldPoint here, out bool outside)
    {
        var s = _sign * (alongY ? here.Y - _start.Y : here.X - _start.X);
        double error = Math.Abs((alongY ? here.X : here.Y) - Interpolate(s));
        outside = error > width;
        var ahead = s + (outside ? lookAhead * .6 : lookAhead);
        if (s < -6 || error > 9 || ahead >= knots[^1].S || s >= knots[^1].S - 3)
            return _end;
        double lateral = Interpolate(ahead);
        return alongY ? new(lateral, _start.Y + _sign * ahead) : new(_start.X + _sign * ahead, lateral);
    }
}
