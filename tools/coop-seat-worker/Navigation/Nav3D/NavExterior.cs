namespace SoulLink.CoopSeat;

internal sealed partial class NavSurface
{
    // SLM2 marks whole triangles from a coarse exterior flood. Recheck the
    // actual extent on the query line, including a stationary XY. All upward
    // sheets participate, even when only one placement may supply support.
    // This is a necessary centreline clearance test. The full swept body
    // still sees the unmodified triangles, including walls and undersides.
    private List<Interval> ClipExterior(List<Interval> spans)
    {
        if (spans.Count < 2) return spans.Count == 0 || spans[0].CollisionOnly ? [] : spans;
        List<Interval> exposed = [];
        Dictionary<Interval, int> tail = [];
        foreach (var (left, right, active) in Slices(spans))
        {
            // Slices cuts at every plane crossing. The midpoint determines
            // order only. The nearest strictly higher plane bounds the gap
            // across this entire open interval, including on sloping roofs.
            double mid = (left + right) / 2;
            active.Sort((a, b) => b.At(mid).CompareTo(a.At(mid)));
            Interval? above = null;
            for (int i = 0; i < active.Count; i++)
            {
                var floor = active[i];
                if (i > 0 && active[i - 1].At(mid) > floor.At(mid)) above = active[i - 1];
                if (floor.CollisionOnly) continue;
                double from = left, to = right;
                if (above is { } roof)
                {
                    double a = roof.At(left) - floor.At(left) - height;
                    double b = roof.At(right) - floor.At(right) - height;
                    if (a <= 0 && b <= 0) continue;
                    if (a <= 0) from = left + (right - left) * (a / (a - b));
                    if (b <= 0) to = left + (right - left) * (a / (a - b));
                }
                if (from >= to) continue;

                // Cuts on other levels must not split a continuous tread or
                // ledge. Never join across a gap, even a submillimetre one.
                if (tail.TryGetValue(floor, out int index) && exposed[index].To == from)
                    exposed[index] = exposed[index] with { To = to };
                else
                {
                    tail[floor] = exposed.Count;
                    exposed.Add(floor with { From = from, To = to });
                }
            }
        }
        exposed.Sort((a, b) => a.From.CompareTo(b.From));
        return exposed;
    }
}
