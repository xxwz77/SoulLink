using System.Globalization;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    // A shield window is an upper bound, not proof that a hit was absorbed.
    // Keep the two observations independent even when base talents match.
    private sealed class ShieldWindow(int durationMs, int cooldownMs)
    {
        internal long ReadyAt { get; private set; }
        internal long ExposureMs { get; private set; }
        internal long CoveredMs { get; private set; }
        private long? _exposedSince;
        internal void Boundary(long now, bool exposed)
        {
            if (_exposedSince is long start && now > start)
            {
                ExposureMs += now - start;
                CoveredMs += Math.Max(0, Math.Min(now, ProtectedUntil) - start);
            }
            _exposedSince = exposed ? now : null;
        }
        internal long ProtectedUntil { get; private set; }
        private long _nextProbe;
        internal bool Needed(long now, int riskMs) =>
            riskMs > 0 && now >= ReadyAt && now >= _nextProbe && now + riskMs > ProtectedUntil;
        internal void Attempt(long now, bool protect = false) => _nextProbe = now + (protect ? cooldownMs : 1600);
        internal void Observe(long? pressedAt, long observed, int remainingMs)
        {
            ReadyAt = observed + remainingMs + 120;
            // A short residual cooldown belongs to a previous cast.
            if (pressedAt is long pressed && remainingMs >= cooldownMs - 3000 && observed - pressed is >= 0 and < 2200)
            {
                // Account for the previous shield before starting the next window.
                Boundary(pressed, _exposedSince.HasValue);
                ProtectedUntil = pressed + durationMs;
            }
        }
    }

    private readonly ShieldWindow _citlali = new(20000, 16000);
    private readonly ShieldWindow _nicole = new(20000, 16000);
    private ShieldWindow? CurrentShield => Avatar switch
    {
        "茜特菈莉" => _citlali, "尼可" => _nicole, _ => null
    };

    // These are existing ground checkpoints on the reviewed east route.
    // Prioritize the approach to the guards, the stairs, then the roof.
    private static int RiskAhead(int id) => id switch
    {
        6 or 11 or 12 => 14500,
        8 or 9 or 13 or 14 => 9000,
        10 => 11000,
        _ => 0
    };

    private void ShieldBoundary(int id)
    {
        bool exposed = id is >= 7 and <= 14;
        long now = Environment.TickCount64;
        _citlali.Boundary(now, exposed && CurrentShield == _citlali);
        _nicole.Boundary(now, exposed && CurrentShield == _nicole);
        if (CurrentShield is { ExposureMs: > 0 } measured && id == 15)
        {
            var percent = 100 * measured.CoveredMs / measured.ExposureMs;
            SoloProgress?.Invoke($"{Avatar} · 风险段预计覆盖 {percent}%（按已确认 E 冷却估算）");
            Shots?.Stage($"shield-risk-{measured.ExposureMs}-cover-{measured.CoveredMs}");
        }
    }

    private static int CooldownMs(string text)
    {
        string value = text.Trim().Replace('，', '.').Replace(',', '.').Replace('。', '.');
        int dot = value.IndexOf('.');
        if (dot is < 1 or > 2 || dot != value.Length - 2 ||
            !double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double seconds)
            || seconds is not (> 0 and <= 16.5)) return 0;
        return (int)Math.Round(seconds * 1000);
    }

    private int ReadShieldCooldown(Mat frame, bool glyphsOnly = false)
    {
        try
        {
            if (frame.Width == 1920 && frame.Height == 1080 && frame.Type() == MatType.CV_8UC3)
            {
                Span<byte> gray = stackalloc byte[CooldownGlyphs.Width * CooldownGlyphs.Height];
                for (int y = 0; y < CooldownGlyphs.Height; ++y)
                    for (int x = 0; x < CooldownGlyphs.Width; ++x)
                    {
                        var bgr = frame.At<Vec3b>(CooldownGlyphs.Y + y, CooldownGlyphs.X + x);
                        gray[y * CooldownGlyphs.Width + x] = Math.Min(bgr.Item0, Math.Min(bgr.Item1, bgr.Item2));
                    }
                if (CooldownGlyphs.Read(gray) is int measured) return measured;
            }
            if (glyphsOnly) return 0;
            var words = _game.ReadText(frame, new Rect(1655, 977, 88, 39));
            return CooldownMs(string.Concat(words.OrderBy(w => w.X).Select(w => w.Text)));
        }
        catch (Exception e) when (e is NavigationFailure or System.Runtime.InteropServices.COMException)
        {
            return 0;
        }
    }

    // Shield damage at the two guarded pots is allowed in this solo trial.
    // No refresh beyond the broken wall, in flight or during a climb.
    private static bool SafeShieldSite(int id, WorldPoint here) => id switch
    {
        6 => here.DistanceTo(GateGround) <= 4 || here.DistanceTo(DoorFoot) <= 2.3,
        8 or 9 => here.X is >= 2662.5 and <= 2669 && here.Y is >= 9438 and <= 9459,
        11 => here.DistanceTo(EastStairTurn) <= 3,
        12 => here is { X: >= 2647 and <= 2665, Y: >= 9437 and <= 9451 },
        13 or 14 => here is { X: >= 2648 and <= 2664.5, Y: >= 9441 and <= 9462 },
        10 => here.DistanceTo(EastStairEntry) <= 2 ||
            here is { X: >= 2663 and <= 2668, Y: >= 9439 and <= 9454 } || here.DistanceTo(new(2665.4, 9453.2)) <= 2.7,
        _ => false
    };

    private long? _pendingShield;
    private long _previousExpiry;
    private int _pendingNode;
    private readonly HashSet<string> _shieldDeferrals = new();

    private void RecordShield(ShieldWindow window, long cast, long observed, int remaining)
    {
        long old = _previousExpiry;
        window.Observe(cast, observed, remaining);
        if (window.ProtectedUntil <= cast || remaining < 13000) return;
        var clock = DateTimeOffset.Now;
        long now = Environment.TickCount64;
        DateTimeOffset At(long tick) => clock.AddMilliseconds(tick - now);
        var actor = window == _nicole ? "nic" : "cit";
        long gap = old == 0 ? 0 : Math.Max(0, cast - old);
        Shots?.Stage($"shield-cd-{remaining}");
        Shots?.ShieldSample($"{actor}-n{_pendingNode}-t{At(cast):HHmmssfff}-cd{remaining}-r{At(window.ReadyAt):HHmmssfff}-e{At(window.ProtectedUntil):HHmmssfff}-gap{gap}");
        SoloProgress?.Invoke($"{Avatar} E {At(cast):HH:mm:ss.fff} · 冷却 {remaining / 1000.0:F1} 秒 · 可补 {At(window.ReadyAt):HH:mm:ss.fff} · 预计结束 {At(window.ProtectedUntil):HH:mm:ss.fff}");
        _shieldDeferrals.Clear();
    }

    private void NoteDeferred(SeatWaypoint node, SeatMotion motion, WorldPoint at)
    {
        if (!InspectBundledPots || !GuardedSolo || CurrentShield is not { } window ||
            node.Id < 7 || node.Id > 14 || window.ProtectedUntil == 0 ||
            !window.Needed(Environment.TickCount64, 9000)) return;
        string reason = motion == SeatMotion.Flying ? "air" : motion == SeatMotion.Climbing ? "climb" :
            SafeShieldSite(node.Id, at) ? "" : "outside";
        if (reason.Length != 0 && _shieldDeferrals.Add(reason))
            Shots?.ShieldSample("defer-" + reason);
    }

    private void ObserveNextShieldFrame(Mat frame)
    {
        if (_pendingShield is not long cast || CurrentShield is not { } window) return;
        long now = Environment.TickCount64;
        if (now - cast > 2100) { _pendingShield = null; return; }
        var remaining = ReadShieldCooldown(frame, true);
        if (remaining < 13000) return;
        RecordShield(window, cast, now, remaining);
        _pendingShield = null;
    }

    private async Task ShieldAsync(SeatWaypoint node, SeatMovement movement)
    {
        int risk = RiskAhead(node.Id);
        if (CurrentShield is not { } window || !window.Needed(Environment.TickCount64, risk) ||
            node.Mode is "fly" or "jump" || _lastPosition is not { } at || at.DistanceTo(node.Point) > (node.Id == 6 ? 6 : 3)) return;
        if (GuardedSolo && (!InspectBundledPots || !SafeShieldSite(node.Id, at) || VerifyStrategyAvatar == null)) return;
        movement.Stop();
        if (VerifyStrategyAvatar != null)
        {
            if (GuardedSolo) await CheckInspectionAvatarAsync();
            else Avatar = await VerifyStrategyAvatar(Avatar, _ct);
            if (CurrentShield != window)
            {
                if (GuardedSolo) throw new NavigationFailure("开盾前出战角色变化，停止保罐验点");
                return;
            }
        }
        Shots?.Stage("shield-before");
        using (var before = GameVision.CaptureIfAvailable(_game, true))
        {
            if (before == null || !_vision.IsMain(before) || _vision.Motion(before) != SeatMotion.Normal) return;
            int remaining = ReadShieldCooldown(before);
            if (remaining > 0)
            {
                window.Observe(null, Environment.TickCount64, remaining);
                return;
            }
        }
        _ct.ThrowIfCancellationRequested();
        var start = Environment.TickCount64;
        _pendingShield = null;
        _previousExpiry = window.ProtectedUntil;
        _pendingNode = node.Id;
        // Only a verified new cooldown reserves the whole cycle in the A3 trial.
        // A hit may cancel E. Probe the HUD again at a safe ground sample.
        window.Attempt(start, GuardedSolo && !Environment.UserName.Equals("A3", StringComparison.OrdinalIgnoreCase));
        _game.Press("E");
        Shots?.Stage("shield-cast");
        for (int attempt = 0; attempt < (GuardedSolo ? 3 : 2); ++attempt)
        {
            await Task.Delay(attempt == 0 ? 420 : 220, _ct);
            using var after = GameVision.CaptureIfAvailable(_game, true);
            if (after == null || !_vision.IsMain(after)) continue;
            var observed = Environment.TickCount64;
            int remaining = ReadShieldCooldown(after);
            if (remaining == 0) continue;
            if (remaining < 13000) { window.Observe(null, observed, remaining); return; }
            RecordShield(window, start, observed, remaining);
            using var evidence = Shots == null ? null : GameVision.CaptureIfAvailable(_game, true);
            if (GuardedSolo && node.Id is 8 or 9 or 13 or 14)
            {
                await Task.Delay(205, _ct);
                Shots?.Stage("shield-post");
                using var frame = GameVision.CaptureIfAvailable(_game, true);
            }
            return;
        }
        if (InspectBundledPots) _pendingShield = start;
        Shots?.Stage("shield-unverified");
        using var missing = Shots == null ? null : GameVision.CaptureIfAvailable(_game, true);
        SoloProgress?.Invoke($"节点 {node.Id} · {Avatar} E 未确认冷却");
    }

    private static IReadOnlyList<SeatCommand> ReserveShield(IReadOnlyList<SeatCommand> commands)
    {
        // Replace only the known double-tap. Retain attacks, loot delays and
        // every other strategy verb, including Kazuha's held E and plunge.
        if (commands is [var attack, { Name: "keypress", Key: "E" }, { Name: "wait", A: 100 },
                { Name: "keypress", Key: "E" }, ..] && attack.Name == "attack")
            return [attack, .. commands.Skip(4)];
        return commands;
    }
}
