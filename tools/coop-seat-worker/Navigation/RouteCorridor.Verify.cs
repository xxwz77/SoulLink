using System.Text;
using System.Text.Json;

namespace SoulLink.CoopSeat;

internal sealed partial record RouteCorridor
{
    internal static void Verify()
    {
        static string Route(string extra) => $$$"""
            {"info":{"map_name":"Teyvat"},"positions":[
              {"id":1,"x":0,"y":0,"type":"teleport","move_mode":"walk"},
              {"id":2,"x":30,"y":0,"type":"target","move_mode":"run","action":"log_output","action_params":"end",
               "soullink_corridor":{"left":3,"right":1{{{extra}}}}},
              {"id":3,"x":35,"y":0,"type":"path","move_mode":"walk"}]}
            """;
        var json = Route(""","holes":[[{"x":12,"y":-2},{"x":12,"y":1},{"x":18,"y":1},{"x":18,"y":-2}]]""");
        static SeatWaypoint[] ReadRoute(string source) =>
            SeatRoute.ReadFileRoute(Encoding.UTF8.GetBytes(source), "万叶", out _);
        static void Reject(Action action)
        {
            try { action(); }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException) { return; }
            throw new InvalidDataException("错误的走廊或封死的禁行区被放行。");
        }
        var nodes = JsonSerializer.Deserialize<SeatWaypoint[]>(JsonSerializer.SerializeToUtf8Bytes(ReadRoute(json)))!;
        if (nodes.Length != 3 || nodes[1].RouteLog != "end" || nodes[0].Corridor != null ||
            nodes[2].Corridor != null || nodes[1].Corridor is not { Left: 3, Right: 1, Holes.Length: 1 } spec)
            throw new InvalidDataException("走廊共享序列化丢失约束，或更改了节点与动作。");

        static void CheckPath(CorridorPlan plan, WorldPoint start, WorldPoint end)
        {
            var path = plan.Path.Samples;
            if (path[0] != start || path[^1] != end || path.Count < 3)
                throw new InvalidDataException("绕行路径起终点错误。");
            for (int i = 1; i < path.Count; i++)
                if (!plan.AllowsForward(path[i-1],path[i]))
                    throw new InvalidDataException($"绕行路径在第 {i} 段逆行、越界或穿过禁行区。");
        }

        WorldPoint start = new(1,0), end = nodes[1].Point;
        var plan = spec.Plan(start,end,null);
        CheckPath(plan,start,end);
        if (!plan.Contains(new(15,2)) || plan.Contains(new(15,0)) || plan.Contains(new(10,-1.01)) ||
            plan.Contains(new(10,3.01)) || plan.Contains(default) || plan.Contains(new(30.01,0)) ||
            plan.Allows(start,end) || plan.AvoidsHoles(new(5,1),new(20,1)) ||
            plan.AllowsForward(new(10,0),new(9,0)) || plan.Contains(new(double.NaN,0)))
            throw new InvalidDataException("走廊宽度、端点、禁行区接触或前向检查错误。");
        var empty = new RouteCorridor(spec.Left,spec.Right,[]);
        var reversed = empty.Plan(end,start,null);
        if (reversed.Contains(new(15,2)) || !reversed.Contains(new(15,-2)) || !reversed.Allows(end,start))
            throw new InvalidDataException("反向走廊左右宽度或路段间禁行区隔离错误。");
        var arch = new AuthoredCurve(default, end, new(new(0,16),new(0,16),[]));
        var original = empty.Plan(default,end,arch);
        if (original.Path != arch || original.Allows(default,end) || !original.Contains(new(15,12)))
            throw new InvalidDataException("走廊误切手绘曲线。");
        WorldPoint[] Box(double x, double y, double w, double h) =>
            [new(x,y),new(x+w,y),new(x+w,y+h),new(x,y+h)];
        var curved = (spec with { Holes = [Box(14,10,2,3)] }).Plan(default,end,arch);
        CheckPath(curved,default,end);
        var inner = (spec with { Right = 3, Holes = [Box(5.66557,9.16067,2,2)] }).Plan(default,end,arch);
        CheckPath(inner,default,end);
        var slalom = new RouteCorridor(3,3,[Box(8,-4,.001,5),Box(20,-1,.001,5)]).Plan(start,end,null);
        CheckPath(slalom,start,end);
        if (slalom.Allows(start,end)) throw new InvalidDataException("短位移漏检薄禁行区。");
        Reject(() => (spec with { Left = 1 }).Plan(start,end,null));
        Reject(() => spec.Plan(new(12,0),end,null));
        Reject(() => spec.Plan(start,new(15,0),null));
        var tunedJson = json.Replace("\"holes\":", """
            "widths":[{"t":0,"left":2},{"t":0.5,"right":6},{"t":1,"left":4}],
            "rules":[{"side":"right","margin":0.6,"pace":"walk"}],"holes":
            """);
        var tuned = JsonSerializer.Deserialize<SeatWaypoint[]>(JsonSerializer.SerializeToUtf8Bytes(ReadRoute(tunedJson)))![1].Corridor!;
        var bypass = tuned.Plan(default,end,null);
        CheckPath(bypass,default,end);
        if (!bypass.Detoured || bypass.Margins is not [.6] || bypass.AxisSamples.Count != bypass.Widths.Count ||
            bypass.Widths[0] != new CorridorSection(0,2,1) || bypass.Widths[^1] != new CorridorSection(1,4,1) ||
            bypass.Widths.Any(w => w.Left is < 2 or > 4 || w.Right is < 1 or > 6) ||
            bypass.Widths.First(w => w.T == .25) != new CorridorSection(.25,2.3125,3.5) ||
            bypass.PaceAt(new(15,-3)) != "walk" || bypass.PaceAt(default) != "auto" ||
            bypass.Path.Samples.Min(p => p.Y) > -2.6 || bypass.AvoidsHoles(new(11,-2.4),new(19,-2.4)) ||
            bypass.Allows(new(11,2),new(19,2)) || !bypass.Allows(new(11,-2.7),new(19,-2.7)))
            throw new InvalidDataException("变宽点插值、指定绕行方向、安全间距或步行规则错误。");
        var left = (tuned with { Rules = [new("left",.5,true,"noSprint")] }).Plan(default,end,null);
        CheckPath(left,default,end);
        if (left.Path.Samples.Max(p => p.Y) < 1.5 || left.PaceAt(new(15,2)) != "noSprint")
            throw new InvalidDataException("指定左绕或禁止冲刺规则错误。");
        var narrow = (spec with { Left = 1.15 }).Plan(default,end,null);
        if (narrow.Margins is not [0] || !narrow.Detoured)
            throw new InvalidDataException("自动安全间距未在狭窄通路回退。");
        Reject(() => (spec with { Left = 1.15, Rules = [new(Margin:.2)] }).Plan(default,end,null));
        Reject(() => (spec with { Rules = [new("right")] }).Plan(default,end,null));
        Reject(() => (spec with { Rules = [new(Enabled:false)] }).Plan(default,end,null));
        try
        {
            tuned.Plan(default,end,null,new CancellationToken(true));
            throw new InvalidDataException("走廊规划未响应取消请求。");
        }
        catch (OperationCanceledException) { }
        foreach (string bad in new[] {
            tunedJson.Replace("\"t\":0.5","\"t\":0"), tunedJson.Replace("\"t\":1","\"t\":1.1"),
            tunedJson.Replace(",\"right\":6",""), tunedJson.Replace("\"margin\":0.6","\"margin\":20.1"),
            tunedJson.Replace("\"side\":\"right\"","\"side\":\"middle\""),
            tunedJson.Replace("\"pace\":\"walk\"","\"pace\":\"dash\""),
            tunedJson.Replace("\"pace\":\"walk\"","\"enabled\":0"), Route(",\"rules\":[{}]") })
            Reject(() => ReadRoute(bad));
        if (ReadRoute(Route(""))[1].Corridor?.Holes.Length != 0 ||
            ReadRoute(Route(",\"holes\":[]"))[1].Corridor?.Holes.Length != 0)
            throw new InvalidDataException("无禁行区的走廊解析失败。");
        var triangle = """[{"x":1,"y":2},{"x":3,"y":2},{"x":3,"y":4}]""";
        Reject(() => ReadRoute(Route(",\"holes\":[" + string.Join(',',Enumerable.Repeat(triangle,33)) + "]")));
        foreach (string bad in new[] {
            json.Replace("\"left\":3", "\"left\":0.09"), json.Replace("\"right\":1", "\"right\":101"),
            json.Replace("run","fly"), json.Replace("\"target\"", "\"orientation\""),
            json.Replace("\"target\"", "\"target\",\"soullink_layer\":\"cave\""),
            json.Replace("\"x\":18,\"y\":1", "\"x\":12,\"y\":-2"),
            json.Replace("\"x\":18,\"y\":1", "\"x\":18,\"y\":-3"),
            json.Replace("\"x\":18,\"y\":1", "\"x\":1e500,\"y\":1"),
            json.Replace("\"holes\":", "\"holes\":null,\"other\":") })
            Reject(() => ReadRoute(bad));
    }
}
