using System.Text.Json;

namespace SoulLink.CoopSeat;

internal sealed record CorridorRule(string Side = "auto", double? Margin = null, bool Enabled = true, string Pace = "auto");
internal sealed record CorridorWidth(double T, double? Left, double? Right);

// Only the author's per-leg constraints cross the shared-compute boundary.
// Compile the geometry later, once the actual teleport arrival is known.
internal sealed partial record RouteCorridor(double Left, double Right, WorldPoint[][] Holes)
{
    public CorridorWidth[] Widths { get; init; } = [];
    public CorridorRule[] Rules { get; init; } = Enumerable.Repeat(new CorridorRule(), Holes.Length).ToArray();

    internal static RouteCorridor Parse(JsonElement value, int id)
    {
        double Number(JsonElement obj, string key)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var field) ||
                field.ValueKind != JsonValueKind.Number || !field.TryGetDouble(out var number) ||
                !double.IsFinite(number) || Math.Abs(number) > 100000)
                throw new InvalidDataException($"节点 {id} 的走廊字段 {key} 无效。");
            return number;
        }

        double Width(JsonElement item, string key)
        {
            double w = Number(item,key);
            if (w is < .1 or > 100)
                throw new InvalidDataException($"节点 {id} 的走廊左右宽度须在 0.1 至 100 之间。");
            return w;
        }
        IEnumerable<JsonElement> ArrayItems(string name, int max)
        {
            if (!value.TryGetProperty(name, out var list)) return [];
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > max)
                throw new InvalidDataException($"节点 {id} 的走廊字段 {name} 须为数组，最多 {max} 项。");
            return list.EnumerateArray();
        }
        double left = Width(value,"left"), right = Width(value,"right");
        var widths = new List<CorridorWidth>();
        foreach (var item in ArrayItems("widths",128))
        {
            double t = Number(item,"t");
            double? l = item.TryGetProperty("left",out _) ? Width(item,"left") : null;
            double? r = item.TryGetProperty("right",out _) ? Width(item,"right") : null;
            if (t is < 0 or > 1 || widths.Count > 0 && t <= widths[^1].T || l == null && r == null)
                throw new InvalidDataException($"节点 {id} 的变宽点须按 0 至 1 的弧长比例严格递增并指定至少一侧宽度。");
            widths.Add(new(t,l,r));
        }
        var rings = new List<WorldPoint[]>();
        foreach (var ring in ArrayItems("holes",32))
        {
            if (ring.ValueKind != JsonValueKind.Array || ring.GetArrayLength() is < 3 or > 128)
                throw new InvalidDataException($"节点 {id} 的每个禁行区须有 3 至 128 个顶点。");
            var points = ring.EnumerateArray().Select(p => new WorldPoint(Number(p, "x"), Number(p, "y"))).ToArray();
            if (!Simple(points))
                throw new InvalidDataException($"节点 {id} 的第 {rings.Count + 1} 个禁行区顶点重复、退化或自交。");
            rings.Add(points);
        }
        var spec = new RouteCorridor(left,right,rings.ToArray()) { Widths = widths.ToArray() };
        if (!value.TryGetProperty("rules",out _)) return spec;
        var rules = ArrayItems("rules",32).ToArray();
        if (rules.Length != rings.Count)
            throw new InvalidDataException($"节点 {id} 的绕行规则与禁行区数量不符。");
        for (int i = 0; i < rules.Length; i++)
        {
            var item = rules[i];
            InvalidDataException Invalid() => new($"节点 {id} 的第 {i+1} 个禁行区绕行规则无效。");
            if (item.ValueKind != JsonValueKind.Object) throw Invalid();
            string Option(string key) => !item.TryGetProperty(key,out var f) ? "auto" :
                f.ValueKind == JsonValueKind.String ? f.GetString()! : throw Invalid();
            string side = Option("side"), pace = Option("pace");
            bool enabled = !item.TryGetProperty("enabled",out var flag) || flag.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw Invalid()
            };
            double? margin = item.TryGetProperty("margin",out _) ? Number(item,"margin") : null;
            if (side is not ("auto" or "left" or "right") || pace is not ("auto" or "noSprint" or "walk") ||
                margin is < 0 or > 20) throw Invalid();
            spec.Rules[i] = new(side,margin,enabled,pace);
        }
        return spec;
    }

    internal CorridorPlan Plan(WorldPoint start, WorldPoint end, AuthoredCurve? curve,
        CancellationToken cancellationToken = default) => new(this,start,end,curve,cancellationToken);

    internal const double Epsilon = 1e-9;
    internal static double Cross(WorldPoint a, WorldPoint b, WorldPoint p) =>
        (b.X-a.X)*(p.Y-a.Y) - (b.Y-a.Y)*(p.X-a.X);

    private static bool Simple(WorldPoint[] ring)
    {
        int n = ring.Length;
        double area = 0;
        for (int i = 0; i < n; i++)
        {
            var a = ring[i];
            var b = ring[(i+1)%n];
            var c = ring[(i+2)%n];
            // Adjacent edges may be collinear, but cannot double back.
            if (a.DistanceTo(b) < 1e-7 || Math.Abs(Cross(a,b,c)) <= Epsilon &&
                (a.X-b.X)*(c.X-b.X) + (a.Y-b.Y)*(c.Y-b.Y) > 0) return false;
            area += Cross(ring[0], a, b);
            for (int j = i+2; j < n; j++)
            {
                if (i == 0 && j == n-1) continue;
                if (Intersects(a,b,ring[j],ring[(j+1)%n])) return false;
            }
        }
        return Math.Abs(area) > Epsilon;
    }

    internal static bool Intersects(WorldPoint a, WorldPoint b, WorldPoint c, WorldPoint d)
    {
        if (Math.Max(a.X,b.X) + Epsilon < Math.Min(c.X,d.X) || Math.Max(c.X,d.X) + Epsilon < Math.Min(a.X,b.X) ||
            Math.Max(a.Y,b.Y) + Epsilon < Math.Min(c.Y,d.Y) || Math.Max(c.Y,d.Y) + Epsilon < Math.Min(a.Y,b.Y))
            return false;
        static bool Straddles(double first, double last) =>
            Math.Min(first, last) <= Epsilon && Math.Max(first, last) >= -Epsilon;
        return Straddles(Cross(a,b,c), Cross(a,b,d)) && Straddles(Cross(c,d,a), Cross(c,d,b));
    }
}
