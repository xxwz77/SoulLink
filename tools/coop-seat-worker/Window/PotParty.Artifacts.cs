using System.Diagnostics;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class PotParty
{
    internal static readonly string[] ArtifactNames = ["冒险家", "幸运儿", "游医", "教官", "战狂", "流放者"];

    private void EnsureArtifactTemplates()
    {
        if (_items.Count == ArtifactNames.Length) return;
        foreach (var name in ArtifactNames)
        {
            if (_items.ContainsKey(name)) continue;
            using var source = GameVision.Load("targetItems", name + ".png");
            var gray = new Mat();
            _items.Add(name, gray);
            Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY);
        }
    }

    // A bounded collection window after the group action. No background captures
    // during map operations, team waits, movement or a change of world.
    internal async Task PickupAsync(CancellationToken ct, Func<Task>? returnToPot = null, Action<string>? confirmed = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var clock = Stopwatch.StartNew();
        long active = 0;
        long recheck = 0;
        int empty = 0;
        var scan = new PickupScan();
        // The right-hand F list supplies candidates only. Count newly visible
        // reward rows on the left, capped by our confirmed interaction attempts.
        Dictionary<string, int>? baseline = null;
        var attempts = new Dictionary<string, int>();
        var credited = new Dictionary<string, int>();
        long inspectAt = long.MaxValue;
        Dictionary<string, int>? Rewards(Mat frame)
        {
            if (!IsMain(frame)) return null;
            try
            {
                var rows = new Dictionary<string, int>();
                foreach (var line in ReadLines(frame, new Rect(10, 260, 605, 535)))
                {
                    string label = string.Concat(line.Select(w => w.Text)).Replace(" ", "");
                    foreach (var name in ArtifactNames)
                    {
                        if (!label.Contains(name, StringComparison.Ordinal)) continue;
                        rows[name] = rows.GetValueOrDefault(name) + 1;
                        break;
                    }
                }
                return rows;
            }
            catch (Exception ex) when (ex is NavigationFailure or System.Runtime.InteropServices.COMException)
            {
                return null; // No evidence, no credit. Never abort the route for OCR.
            }
        }
        void Credit(Mat frame)
        {
            if (confirmed == null || baseline == null || Rewards(frame) is not { } rows) return;
            foreach (var (name, count) in attempts)
            {
                int delta = Math.Min(count, rows.GetValueOrDefault(name) - baseline.GetValueOrDefault(name));
                while (credited.GetValueOrDefault(name) < delta)
                {
                    credited[name] = credited.GetValueOrDefault(name) + 1;
                    confirmed(name);
                }
            }
        }
        while (clock.ElapsedMilliseconds < 6500)
        {
            ct.ThrowIfCancellationRequested();
            if (returnToPot != null && clock.ElapsedMilliseconds >= recheck && !scan.Confirming)
            {
                await returnToPot();
                // A changed position invalidates the previous pickup prompt.
                scan = new PickupScan();
                empty = 0;
                active = clock.ElapsedMilliseconds;
                recheck = active + 700;
            }
            int delay = 70;
            using (var frame = _game.Capture())
            {
                var observation = InspectLoot(frame);
                empty = observation == null ? empty + 1 : 0;
                var decision = scan.Next(observation);
                ct.ThrowIfCancellationRequested();
                if (decision != 0)
                {
                    active = clock.ElapsedMilliseconds;
                    if (decision == 1)
                    {
                        if (confirmed != null && observation?.Name is { } name)
                        {
                            baseline ??= Rewards(frame);
                            if (baseline != null)
                            {
                                attempts[name] = attempts.GetValueOrDefault(name) + 1;
                                inspectAt = Math.Min(inspectAt, clock.ElapsedMilliseconds + 600);
                            }
                        }
                        _game.Press("F");
                        delay = 170;
                    }
                    else
                    {
                        _game.Wheel(decision);
                        delay = 145;
                    }
                }
                else if (scan.Confirming) active = clock.ElapsedMilliseconds;
                if (clock.ElapsedMilliseconds >= inspectAt)
                {
                    Credit(frame);
                    inspectAt = clock.ElapsedMilliseconds + 900;
                }
            }
            if (empty >= 3 && clock.ElapsedMilliseconds - active >= (active == 0 ? 480 : 350)) break;
            if (clock.ElapsedMilliseconds >= 1150 && clock.ElapsedMilliseconds - active >= 550) break;
            await Task.Delay(delay, ct);
        }
        if (baseline != null && credited.Values.Sum() < attempts.Values.Sum())
        {
            using var reward = GameVision.CaptureIfAvailable(_game, true);
            if (reward != null) Credit(reward);
        }
    }

    // Driven synchronously by the combat script, never from another input thread.
    internal sealed class LiftPickup(PotParty owner, DebugShots? shots, Action<string,int> confirmed) : IDisposable
    {
        private readonly PickupScan scan = new();
        private readonly List<(string Name, int Stars, Mat Icon)> presses = [];
        private Mat? before;
        private long next, last;
        private int clearFrames;
        private bool scanning;
        internal void Start() => scanning = true;
        internal void Poll(CancellationToken ct)
        {
            if (!scanning || Environment.TickCount64 < next || presses.Count >= 12) return;
            ct.ThrowIfCancellationRequested();
            using var frame = GameVision.CaptureIfAvailable(owner._game, true);
            if (frame == null) return;
            var candidate = owner.InspectLoot(frame);
            clearFrames = candidate == null && owner.IsMain(frame) ? clearFrames + 1 : 0;
            var input = scan.Next(candidate);
            next = Environment.TickCount64 + 32;
            if (input == 0) return;
            ct.ThrowIfCancellationRequested();
            if (input == 1 && candidate is { Name: { } name, Offset: 0, HasF: true } selected)
            {
                before ??= ReceiptStrip(frame);
                using var icon = new Mat(frame, new Rect(1173, selected.Y - 16, 32, 32));
                presses.Add((name, selected.Stars, icon.Clone()));
                shots?.MarkLoot($"try-{name}-{selected.Stars}-y{selected.Y}");
                owner._game.Press("F");
                last = Environment.TickCount64;
                next = last + 92;
            }
            else if (Math.Abs(input) == 120)
            {
                owner._game.Wheel(input);
                next = Environment.TickCount64 + 115;
            }
        }
        private static Mat ReceiptStrip(Mat frame)
        {
            using var strip = new Mat(frame, new Rect(106, 254, 58, 580));
            return strip.Clone();
        }
        internal static int FindReceiptRow(Mat strip, Mat icon, HashSet<int> seen)
        {
            // On the A3 HUD the 32px prompt icon maps to 26–28px on the left.
            // Mask the same row at every scale, even while the list is moving.
            using var scaled = new Mat();
            using var scores = new Mat();
            double best = .79;
            int result = -1;
            for (int side = 26; side <= 28; ++side)
            {
                Cv2.Resize(icon, scaled, new Size(side, side), interpolation: InterpolationFlags.Linear);
                Cv2.MatchTemplate(strip, scaled, scores, TemplateMatchModes.CCoeffNormed);
                foreach (int y in seen)
                {
                    using var row = scores.RowRange(Math.Max(0, y - 24), Math.Min(scores.Rows, y + 25));
                    row.SetTo(Scalar.Black);
                }
                Cv2.MinMaxLoc(scores, out _, out double score, out _, out Point peak);
                if (score >= best)
                {
                    best = score;
                    result = peak.Y;
                }
            }
            return result;
        }
        internal async Task DrainAsync(CancellationToken ct, bool final)
        {
            if (!scanning) return;
            clearFrames = 0;
            long start = Environment.TickCount64;
            while (Environment.TickCount64 - start < (final ? 2500 : 1500))
            {
                Poll(ct);
                if (clearFrames >= (final ? 3 : 2) && !scan.Confirming &&
                    Environment.TickCount64 - last >= 185) break;
                await Task.Delay(40,ct);
            }
            if (!final) return;
            scanning = false;
            if (clearFrames == 0) shots?.MarkLoot("check-list");
            if (before == null) return;
            // Mora can fill all five slots. Only wait for the queue if something
            // is still missing. Never send an input based on a delayed receipt.
            HashSet<int> credited = [];
            foreach (int due in new[] { 550, 1030, 1610, 2150 })
            {
                ct.ThrowIfCancellationRequested();
                long delay = due - (Environment.TickCount64 - last);
                if (delay > 0) await Task.Delay((int)delay, ct);
                using var receipt = GameVision.CaptureIfAvailable(owner._game, true);
                if (receipt == null || !owner.IsMain(receipt)) continue;
                shots?.MarkLoot(due == 550 ? "reward" : "reward-late");
                using var after = ReceiptStrip(receipt);
                HashSet<int> seen = [];
                for (int i = 0; i < presses.Count; ++i)
                {
                    var item = presses[i];
                    int y = FindReceiptRow(after, item.Icon, seen);
                    if (y < 0) continue;
                    // Reserve rows even for previously credited items. Scrolling
                    // must not turn one receipt into two identical artifacts.
                    seen.Add(y);
                    if (credited.Contains(i) || FindReceiptRow(before, item.Icon, []) >= 0) continue;
                    credited.Add(i);
                    confirmed(item.Name, item.Stars);
                }
                if (credited.Count == presses.Count) return;
            }
            shots?.MarkLoot($"pending-{presses.Count - credited.Count}");
        }
        public void Dispose()
        {
            before?.Dispose();
            foreach (var item in presses) item.Icon.Dispose();
        }
    }

    // The receipt uses white text for both tiers. Measure only the
    // selected right-hand name, excluding the icon and adjacent rows.
    internal static int PromptStars(Mat frame, int y)
    {
        if (frame.Width < 1300 || y < 15 || y + 15 > frame.Height) return 0;
        int white = 0, green = 0;
        for (int row = y - 14; row < y + 14; ++row)
        for (int x = 1220; x < 1300; ++x)
        {
            var px = frame.At<Vec3b>(row,x);
            int b = px.Item0, g = px.Item1, r = px.Item2;
            if (g >= 165 && g - r >= 22 && g - b >= 65 && r >= 90) ++green;
            else if (Math.Min(r,Math.Min(g,b)) >= 155 && Math.Max(r,Math.Max(g,b)) - Math.Min(r,Math.Min(g,b)) <= 33) ++white;
        }
        if (green >= 60 && green > white * 2) return 2;
        return white >= 65 && white > 3 * green ? 1 : 0;
    }

    internal readonly record struct Loot(string? Name, int Y, int Offset, bool Scrollable, bool HasF = true, int Stars = 0);
    internal sealed class PickupScan
    {
        private Loot? previous;
        private int searches, scrolls;
        internal bool Confirming => previous.HasValue;

        // 1 = verified F row, +/-120 = one wheel detent, 0 = no input.
        internal int Next(Loot? observation)
        {
            var last = previous;
            previous = null;
            if (observation is not { } now) return 0;
            if ((!now.HasF || now.Offset != 0) && scrolls >= 14 ||
                now.Name == null && (!now.Scrollable || searches >= 12 || scrolls >= 14)) return 0;
            if (last is not { } prior || prior.Name != now.Name || prior.Stars != now.Stars || prior.Scrollable != now.Scrollable || prior.HasF != now.HasF ||
                Math.Abs(prior.Y - now.Y) > 3 || Math.Abs(prior.Offset - now.Offset) > 3)
            {
                previous = now;
                return 0;
            }
            if (now.HasF && now.Name != null && now.Offset == 0)
            {
                searches = scrolls = 0;
                return 1;
            }
            scrolls++;
            // Wheel-only lists reveal the selection by scrolling. Even a label
            // exactly at the wheel's height cannot authorize an F press.
            if (!now.HasF && now.Offset == 0 && now.Name != null) return scrolls % 2 == 1 ? -120 : 120;
            if (now.Name == null) return searches++ < 4 ? -120 : 120;
            return now.Offset > 0 ? -120 : 120;
        }
    }

    internal Loot? InspectLoot(Mat frame)
    {
        var selected = SinglePrompt(frame, out bool ambiguous);
        if (ambiguous) return null;
        var wheel = GameVision.Match(frame, PartyAsset("拾取滚轮"), new Rect(1017, 496, 82, 85), 0.82);
        if ((selected ?? wheel) is not Point prompt || !IsMain(frame)) return null;
        // When F is hidden, require the vertical thumb in addition to the wheel glyph.
        if (selected == null && !ListThumbVisible(frame)) return null;
        EnsureArtifactTemplates();
        using var column = new Mat(frame, new Rect(1208, 315, 114, 450));
        using var gray = new Mat();
        Cv2.CvtColor(column, gray, ColorConversionCodes.BGR2GRAY);
        var visible = new List<(string Name, int Y)>();
        foreach (var (name, template) in _items)
        {
            // Scan the text column once per template. No assumption on row height
            // or sorting. Suppress duplicate peaks but retain same-name drops.
            using var strip = new Mat(gray, new Rect(0, 0, template.Width + 24, gray.Height));
            using var scores = new Mat();
            Cv2.MatchTemplate(strip, template, scores, TemplateMatchModes.CCoeffNormed);
            for (int i = 0; i < 12; i++)
            {
                Cv2.MinMaxLoc(scores, out _, out double score, out _, out Point peak);
                if (score < 0.85) break;
                visible.Add((name, 315 + peak.Y + template.Height / 2));
                using var rows = scores.RowRange(Math.Max(0, peak.Y - 18), Math.Min(scores.Rows, peak.Y + 19));
                rows.SetTo(Scalar.All(0));
            }
        }
        if (visible.Count == 0)
            return wheel == null ? null : new Loot(null, prompt.Y, 0, true, selected != null);
        var nearest = visible.MinBy(item => Math.Abs(item.Y - prompt.Y));
        if (visible.Count(item => Math.Abs(item.Y - nearest.Y) < 22) != 1) return null;
        int offset = nearest.Y - prompt.Y;
        if (Math.Abs(offset) <= 3) offset = 0;
        else if (Math.Abs(offset) < 30) return null; // between rows, animation in progress
        return new Loot(nearest.Name, prompt.Y, offset, wheel != null, selected != null,
            offset == 0 && selected != null ? PromptStars(frame, nearest.Y) : 0);
    }

    private static bool ListThumbVisible(Mat frame)
    {
        using var region = new Mat(frame, new Rect(1487, 350, 31, 380));
        using var light = new Mat();
        Cv2.InRange(region, Scalar.All(170), Scalar.All(255), light);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 28));
        Cv2.Erode(light, light, kernel);
        return Cv2.CountNonZero(light) > 0;
    }

    private Point? SinglePrompt(Mat frame, out bool ambiguous)
    {
        ambiguous = false;
        var icon = _templates["F"];
        if (GameVision.Match(frame, icon, FIconArea, 0.95) is not Point hit) return null;
        int top = hit.Y - icon.Height / 2, bottom = top + icon.Height;
        var above = new Rect(FIconArea.X, FIconArea.Y, FIconArea.Width, top - FIconArea.Y);
        var below = new Rect(FIconArea.X, bottom, FIconArea.Width, FIconArea.Bottom - bottom);
        ambiguous = GameVision.Match(frame, icon, above, 0.95) != null ||
            GameVision.Match(frame, icon, below, 0.95) != null;
        return ambiguous ? null : hit;
    }

}
