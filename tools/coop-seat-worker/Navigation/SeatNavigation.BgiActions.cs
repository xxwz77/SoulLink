namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    private long? _bgiRouteStarted;
    private Dictionary<string, long>? _skillTimes;
    private Dictionary<string, long> _bgiLastSkillInput => _skillTimes ??= new(StringComparer.Ordinal);

    private void BgiSkillInput()
    {
        if (_bgiRouteStarted.HasValue) _bgiLastSkillInput[PotRoutes.AvatarKey(Avatar)] = Environment.TickCount64;
    }

    private static long BgiSkillReadyAt(long now, long lastInput, int maximum, int observed) =>
        (observed > 0 ? now + observed : lastInput + maximum) + 250;

    private async Task WaitBgiSkillReadyAsync(int maximum)
    {
        if (maximum == 0 || _bgiRouteStarted is not { } started)
            throw new NavigationFailure("战技角色或路线执行状态未核验。");

        long deadline = Environment.TickCount64 + maximum + 2000;
        while (true)
        {
            _ct.ThrowIfCancellationRequested();
            int remaining = ReadBgiSkillCooldown();
            long now = Environment.TickCount64;
            long due = BgiSkillReadyAt(now, _bgiLastSkillInput.GetValueOrDefault(PotRoutes.AvatarKey(Avatar), started), maximum, remaining);
            if (due <= now) break;
            if (due > deadline) throw new NavigationFailure("战技冷却未在预计时间内结束，未按技能键。");
            await Task.Delay((int)Math.Max(1, due - Environment.TickCount64), _ct);
        }

        using var party = new PotParty(_game);
        string active = await party.DeployedAvatarAsync(_ct);
        if (PotRoutes.AvatarKey(active) != PotRoutes.AvatarKey(Avatar))
            throw new NavigationFailure("出战角色发生变化，未按路线战技键。");
        _ct.ThrowIfCancellationRequested();
        if (ReadBgiSkillCooldown() > 0)
            throw new NavigationFailure("未确认可安全释放战技。");
    }

    private async Task WaitAndUseBgiSkillAsync(int holdMs, int? maximum = null)
    {
        await WaitBgiSkillReadyAsync(maximum ?? SeatRoute.BgiSkillCooldown(Avatar, holdMs > 0));
        _ct.ThrowIfCancellationRequested();
        if (holdMs == 0) _game.Press("E");
        else
        {
            _game.KeyDown("E");
            try { await Task.Delay(holdMs, _ct); }
            finally { _game.KeyUp("E"); }
        }
        BgiSkillInput();
    }

    private int ReadBgiSkillCooldown()
    {
        using var frame = GameVision.CaptureIfAvailable(_game, fresh: true);
        if (frame == null || !_vision.IsMain(frame) || _vision.Motion(frame) != SeatMotion.Normal)
            throw new NavigationFailure("未确认角色在地面且战技界面可用，取消战技。");
        return ReadShieldCooldown(frame);
    }

    // BGI uses camera recentering between short arcs. The original motion is
    // requested explicitly by the route and never used as generic recovery.
    private async Task PickAroundBgiAsync(int turns)
    {
        var arcs = BgiPickupArcs(turns);
        _game.ReleaseAll();
        _bearing.Reset();
        _lastPosition = null;
        try
        {
            foreach (var arc in arcs)
            {
                _ct.ThrowIfCancellationRequested();
                await HoldMouseAsync("middle", ScriptClickMs);
                await Task.Delay(500, _ct);
                await MoveAfterTurn("S", arc.Back);
                await MoveAfterTurn("A", arc.Lateral);

                _game.KeyDown("A");
                try
                {
                    await Task.Delay(30, _ct);
                    for (int n = 0; n < 6; n++)
                    {
                        await HoldMouseAsync("middle", ScriptClickMs);
                        await Task.Delay(arc.Edge, _ct);
                    }
                }
                finally { _game.KeyUp("A"); }
                await Task.Delay(200, _ct);
            }
        }
        finally { _game.ReleaseAll(); }

        async Task MoveAfterTurn(string turn, int forward)
        {
            _game.Press(turn);
            await Task.Delay(200, _ct);
            await HoldMouseAsync("middle", ScriptClickMs);
            await Task.Delay(500, _ct);
            if (forward <= 0) return;
            _game.KeyDown("W");
            try { await Task.Delay(forward, _ct); }
            finally { _game.KeyUp("W"); }
            await Task.Delay(200, _ct);
        }
    }

    private static (int Back, int Lateral, int Edge)[] BgiPickupArcs(int turns)
    {
        if (turns is < 1 or > 6) throw new InvalidDataException("绕圈拾取支持 1 到 6 圈。");
        const double speed = 1.1, circle = 33000, radius = circle / (2 * Math.PI);
        const double reset = 350 * speed, mix = (reset / circle + .25) * 2 * Math.PI;
        var (mixedX, mixedY) = ArcPoint(reset / mix, mix);
        double previousRadius = 0, previousAngle = 0;
        var result = new (int Back, int Lateral, int Edge)[turns];
        for (int i = 0; i < turns; i++)
        {
            double edge = 600 + i * 400;
            double angle = (edge / circle + .25) * Math.PI;
            var (restX, restY) = ArcPoint(radius, 2 * angle - mix);
            double x = mixedX - restX, y = mixedY + restY;
            double nextRadius = double.Hypot(x, y) / (2 * speed * Math.Sin(angle));
            result[i] = ((int)Math.Round(previousRadius * Math.Sin(previousAngle)) + 200,
                (int)Math.Round(nextRadius - previousRadius * Math.Cos(previousAngle)), (int)Math.Round(edge / speed));
            previousRadius = nextRadius;
            previousAngle = angle - mix + Math.Atan2(x, y) + Math.PI / 2;
        }
        return result;

        static (double X, double Y) ArcPoint(double radius, double angle) =>
            (radius * (1 - Math.Cos(angle)), radius * Math.Sin(angle));
    }
}
