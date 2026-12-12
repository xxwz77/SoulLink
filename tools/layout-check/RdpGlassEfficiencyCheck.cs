using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SoulLink.Services;
using SoulLink.Theme;

internal static class RdpGlassEfficiencyCheck
{
    [STAThread]
    private static int Main()
    {
        CheckGlass();
        CheckDemandAsync().GetAwaiter().GetResult();
        Console.WriteLine("RDP-GLASS-EFFICIENCY-PASS");
        return 0;
    }

    private static async Task CheckDemandAsync()
    {
        var clock = new ManualClock();
        RdpLiveDemand.CaptureIdentity? owner = new(21, 140, "acct-a");
        var reply = new TaskCompletionSource<(bool, bool)?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        var probe = new RdpLiveDemand.CaptureProbe(clock, () => owner, () => { requests++; return reply.Task; });
        var overlapping = Enumerable.Range(0, 16).Select(_ => probe.ReadAsync()).ToArray();
        Require(requests == 1 && overlapping.All(task => ReferenceEquals(overlapping[0], task)), "One request for 16 overlapping tabs");
        reply.SetResult((false, true));
        Require((await Task.WhenAll(overlapping)).All(result => result == (false, true)), "Recording shared with all waiting tabs");
        clock.Advance(299);
        Require(await probe.ReadAsync() == (false, true) && requests == 1, "Nearby completed sample reused");
        clock.Advance(1);
        reply = new();
        var retiring = probe.ReadAsync();
        Require(requests == 2, "Expired active sample forces a new query");
        var old = reply;
        owner = new(22, 141, "acct-b");
        reply = new();
        var fresh = probe.ReadAsync();
        old.SetResult((true, true));
        Require(await retiring == null, "Prior login cannot renew capture after account change");
        reply.SetResult(null);
        Require(await fresh == null, "Unavailable status stays unknown");
        reply = new();
        var retry = probe.ReadAsync();
        reply.SetResult((false, false));
        Require(await retry == (false, false) && requests == 4, "Missing status is not cached");
        probe.Invalidate();
        reply = new();
        var reconnect = probe.ReadAsync();
        reply.SetResult((true, false));
        Require(await reconnect == (true, false) && requests == 5, "Same-owner reconnect invalidates a completed sample");

        var relay = new RelayClient(30) { IsConnected = true, AgentPid = 130, AccountId = "account-live", DeliverySessionLogon = 501 };
        RelayClient.Register(relay);
        var pendingReply = new TaskCompletionSource<RelayClient.Reply?>();
        relay.Send = () => pendingReply.Task;
        var tabs = Enumerable.Range(0, 16).Select(_ => RdpLiveDemand.ReadCaptureAsync(relay, 30)).ToArray();
        Require(relay.Requests == 1 && await RdpLiveDemand.ReadCaptureAsync(relay, 31) == null, "Only the exact session shares the registered relay");
        relay.RetiringForEngineUpdate = true;
        pendingReply.SetResult(new(true, 30, "viewers=0|recording=1"));
        Require((await Task.WhenAll(tabs)).All(result => result == null), "A retiring relay cannot publish a late reply");
        var next = new RelayClient(30) { IsConnected = true, AgentPid = 131, AccountId = "account-live", DeliverySessionLogon = 501 };
        RelayClient.Register(next);
        next.Send = () => Task.FromResult<RelayClient.Reply?>(new(true, 31, "viewers=2|recording=1"));
        Require(await RdpLiveDemand.ReadCaptureAsync(next, 30) == null, "Mismatched reply session is rejected");
        next.Send = () => Task.FromResult<RelayClient.Reply?>(new(true, 30, "capture=active|viewers=2|recording=0"));
        Require(await RdpLiveDemand.ReadCaptureAsync(next, 30) == (true, false) && next.Requests == 2, "Replacement relay reads its own fresh status");
        using var watching = RdpLiveDemand.Begin("acct-a", 30);
        Require(RdpLiveDemand.HasViewers("acct-a", 30) && !RdpLiveDemand.HasViewers("acct-b", 30), "Existing tunnel viewer lease stays account scoped");
        Console.WriteLine("Capture demand: 16 simultaneous tab reads -> 1 status request, 300 ms sample, exact transport and recording preserved.");
    }

    private static void CheckGlass()
    {
        var palette = DesktopPalette.Featured[1];
        var bounds = new Rect(0, 0, 800, 600);
        var page = new Rect(153, 61, 626, 508);
        var cache = new GlassReliefCache();
        GlassReliefCache.Plate[] plates = [new(new Rect(9, 47, 134, 522), 17, -1), new(new Rect(166, 25, 280, 116), 15, 0),
            new(new Rect(470, 251, 284, 115), 16, 1), new(new Rect(166.25, 497.75, 590, 140), 19, 2)];
        var composed = cache.Compose(palette, bounds, page, plates);
        Require(ReferenceEquals(composed, cache.Compose(palette, bounds, page, plates)), "Unchanged geometry and palette reuse the entire scene");
        Require(composed.Mask.FillContains(new Point(35, 50)) && !composed.Mask.FillContains(new Point(250, 55)) &&
            composed.Mask.FillContains(new Point(250, 80)) && !composed.Mask.FillContains(new Point(250, 575)), "Clips page plates and retains independent navigation rail");
        ComparePixels(OldBrush(plates, palette, bounds, page), composed.Brush, bounds);
        plates[1] = plates[1] with { Bounds = new Rect(166, 38, 280, 116) };
        var moved = cache.Compose(palette, bounds, page, plates);
        Require(!ReferenceEquals(composed, moved), "Scrolled or relocated geometry invalidates the scene");
        ComparePixels(OldBrush(plates, palette, bounds, page), moved.Brush, bounds);
        var recolored = palette with { Accent = Colors.DeepPink, Motif = Colors.LightBlue };
        var colorScene = cache.Compose(recolored, bounds, page, plates);
        Require(!ReferenceEquals(moved, colorScene), "Color change with same theme identifier invalidates the scene");
        ComparePixels(OldBrush(plates, recolored, bounds, page), colorScene.Brush, bounds);

        var manyPlates = Enumerable.Range(0, 18).Select(index => new GlassReliefCache.Plate(
            new Rect(161 + index % 2 * 310, 62 + index / 2 * 53, 299, 90), 18, index % 3)).ToArray();
        _ = OldBrush(manyPlates, palette, bounds, page);
        _ = cache.Compose(palette, bounds, page, manyPlates);
        Measure("Glass rebuild before", current => _ = OldBrush(current, palette, bounds, page));
        Measure("Glass scene reuse", current => _ = cache.Compose(palette, bounds, page, current));

        void Measure(string label, Action<GlassReliefCache.Plate[]> action)
        {
            var samples = new List<(double Ms, long Allocated)>();
            var frames = Enumerable.Range(0, 90).Select(frame => manyPlates.Select(plate =>
            {
                var rect = plate.Bounds;
                rect.Offset(0, -frame * .3);
                return plate with { Bounds = rect };
            }).ToArray()).ToArray();
            for (int i = 0; i < 9; i++)
            {
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                long at = Stopwatch.GetTimestamp();
                foreach (var frame in frames) action(frame);
                samples.Add((Stopwatch.GetElapsedTime(at).TotalMilliseconds, GC.GetAllocatedBytesForCurrentThread() - allocated));
            }
            Console.WriteLine($"{label}, 90 scroll positions x 18 plates, median of 9: {samples.Select(sample => sample.Ms).Order().ElementAt(4):F2} ms, " +
                $"{samples.Select(sample => sample.Allocated).Order().ElementAt(4):N0} B managed allocation.");
        }
    }

    private static DrawingBrush OldBrush(GlassReliefCache.Plate[] plates, DesktopPalette palette, Rect bounds, Rect page)
    {
        var drawing = new DrawingGroup();
        var mask = new GeometryGroup { FillRule = FillRule.Nonzero };
        using (var context = drawing.Open())
        {
            int first = 0;
            if (plates[0].Pattern < 0)
            {
                var rail = plates[0];
                GlassMaterial.Draw(context, rail.Bounds, rail.Radius, palette, -1);
                mask.Children.Add(new RectangleGeometry(rail.Bounds, rail.Radius, rail.Radius));
                first = 1;
            }
            context.PushClip(new RectangleGeometry(new Rect(page.X - 9, page.Y, page.Width + 18, page.Height + 10)));
            for (int i = first; i < plates.Length; i++)
            {
                var plate = plates[i];
                GlassMaterial.Draw(context, plate.Bounds, plate.Radius, palette, plate.Pattern);
                var glass = new RectangleGeometry(plate.Bounds, plate.Radius, plate.Radius);
                mask.Children.Add(page.Contains(plate.Bounds) ? glass : new CombinedGeometry(GeometryCombineMode.Intersect, glass, new RectangleGeometry(page)));
            }
            context.Pop();
        }
        mask.Freeze();
        return new DrawingBrush(drawing) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = bounds,
            ViewportUnits = BrushMappingMode.Absolute, Viewport = bounds };
    }

    private static void ComparePixels(DrawingBrush old, DrawingBrush current, Rect bounds)
    {
        byte[] before = Render(old), after = Render(current);
        int largest = 0, changed = 0;
        for (int i = 0; i < before.Length; i++)
        {
            int delta = Math.Abs(before[i] - after[i]);
            if (delta != 0) changed++;
            largest = Math.Max(largest, delta);
        }
        Console.WriteLine($"Glass pixels: {changed:N0}/{before.Length:N0} channels changed; max difference {largest}.");
        Require(largest <= 2 && changed < before.Length / 100, "Cached glass matches previous visual output");

        byte[] Render(Brush brush)
        {
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen()) drawing.DrawRectangle(brush, null, bounds);
            int width = (int)bounds.Width, height = (int)bounds.Height;
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            return pixels;
        }
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidDataException(detail);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _now;
        internal void Advance(long milliseconds) => _now += milliseconds;
    }
}

namespace SoulLink.Services
{
    internal sealed class RelayClient(int id)
    {
        private static readonly Dictionary<int, RelayClient> Registry = new();
        public int SessionId { get; } = id;
        public bool IsConnected { get; set; }
        public int AgentPid { get; set; }
        public long DeliverySessionLogon { get; set; }
        public string? AccountId { get; set; }
        public bool RetiringForEngineUpdate { get; set; }
        public event Action<RelayClient, bool>? StateChanged;
        public int Requests { get; private set; }
        public Func<Task<Reply?>> Send { get; set; } = () => Task.FromResult<Reply?>(null);
        public record Reply(bool Ok, int SessionId, string Message);
        public Task<Reply?> RecordStatusAsync() { Requests++; return Send(); }
        public static RelayClient? FindBySession(int session) => Registry.GetValueOrDefault(session);
        public static void Register(RelayClient relay)
        {
            Registry[relay.SessionId] = relay;
            relay.StateChanged?.Invoke(relay, true);
        }
    }
}
