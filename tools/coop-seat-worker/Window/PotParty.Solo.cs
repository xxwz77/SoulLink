using System.Diagnostics;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class PotParty
{
    private static readonly TimeSpan CoopExitWait = TimeSpan.FromSeconds(60);
    private static readonly Rect CoopExitArea = new(1170, 140, 740, 925);

    internal enum GuestHoldStatus { Unknown, Holding, Solo }

    internal bool IsGuestPanel(Mat frame) =>
        !IsMain(frame) && GameVision.Match(frame, _templates["leaveTeam"], CoopExitArea, UiThreshold) is not null &&
        GameVision.Match(frame, _templates["kickAll"], CoopExitArea, UiThreshold) is null;

    internal async Task<GuestHoldStatus> ObserveGuestHoldAsync(CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var previous = GuestHoldStatus.Unknown;
        while (watch.Elapsed < CoopExitWait)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = GameVision.CaptureIfAvailable(_game);
            var current = GuestHoldStatus.Unknown;
            if (frame is not null)
            {
                if (IsMain(frame))
                {
                    current = FindPlayerIndex(frame) switch
                    {
                        0 => GuestHoldStatus.Solo,
                        > 1 => GuestHoldStatus.Holding,
                        _ => GuestHoldStatus.Unknown
                    };
                }
                else if (IsGuestPanel(frame))
                    current = GuestHoldStatus.Holding;
            }
            if (current != GuestHoldStatus.Unknown && current == previous) return current;
            previous = current;
            await Task.Delay(watch.ElapsedMilliseconds < 3_000 ? 320 : 800, ct);
        }
        return GuestHoldStatus.Unknown;
    }

    internal (string Name, Point Center)? Permission(Mat frame)
    {
        // Only the dark text in the closed field represents the current setting.
        var field = new Rect(130, 989, 520, 60);
        (string, Point)? result = null;
        foreach (var name in new[] { "确认后可加入", "不允许加入", "直接加入" })
        {
            if (GameVision.Match(frame, _templates[name], field, UiThreshold) is not { } hit) continue;
            if (result.HasValue) return null;
            result = (name, hit);
        }
        return result;
    }

    internal Point? ConfirmOption(Mat frame) => GameVision.Match(frame, _templates["设置确认后可加入"],
        new Rect(130, 945, 520, 44), UiThreshold);

    private async Task<bool> VerifyControlAsync(bool allowChange, Action<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _game.Press("F2");
        bool opened = false, selected = false;
        string? previous = null;
        var phase = Stopwatch.StartNew();
        while (phase.Elapsed < PartyUiWait)
        {
            await Task.Delay(300, ct);
            using var frame = GameVision.CaptureIfAvailable(_game);
            if (frame is null || IsMain(frame) || Permission(frame) is not { } setting)
            {
                previous = null;
                continue;
            }
            if (previous != setting.Name) { previous = setting.Name; continue; }
            ct.ThrowIfCancellationRequested();
            if (setting.Name == "确认后可加入")
            {
                if (ConfirmOption(frame) != null) continue;
                _game.Press("Escape");
                return selected;
            }
            if (!allowChange) throw new NavigationFailure("世界权限未保持为确认后可加入");
            if (selected) continue;
            if (ConfirmOption(frame) is { } option)
            {
                _game.Click(option.X, option.Y);
                selected = true;
                previous = null;
                phase.Restart();
            }
            else if (!opened)
            {
                progress?.Invoke($"世界权限为{setting.Name}，切换为确认后可加入");
                _game.Click(setting.Center.X, setting.Center.Y);
                opened = true;
                phase.Restart();
            }
        }
        throw new NavigationFailure("无法确认世界权限为确认后可加入");
    }

    // Only after two matching player observations.
    // A delayed forced release must never kick a new party or leave a different host.
    internal async Task LeaveAssignedHostAsync(string expectedHost, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        using var screens = new GameScreens();
        var recovery = new ScreenRecovery();
        (int? Player, Point? Leave, Point? Kick)? previous = null;
        bool opened = false;
        while (watch.Elapsed < CoopExitWait)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = GameVision.CaptureIfAvailable(_game);
            if (watch.Elapsed >= CoopExitWait) break;
            (int? Player, Point? Leave, Point? Kick)? observed = frame is null ? null : IsMain(frame)
                ? (FindPlayerIndex(frame), null, null)
                : (null, GameVision.Match(frame, _templates["leaveTeam"], CoopExitArea, UiThreshold),
                    GameVision.Match(frame, _templates["kickAll"], CoopExitArea, UiThreshold));
            // A canceled join may still show UID results, without a leave button.
            // Dismiss only a stable search screen. Still require two solo frames below.
            if (frame != null && observed is (null, null, null) &&
                screens.IsSearchPanel(_game, frame) && screens.Detect(_game, frame) == GameScreen.Coop)
            {
                recovery.ReturnIfStable(_game, GameScreen.Coop, ct);
                previous = null;
                await Task.Delay(320, ct);
                continue;
            }
            recovery.InterruptObservation();
            if (observed is { } current && observed == previous)
            {
                if (current.Player == 0) return;
                if (current.Player == 1 || current.Kick is not null)
                    throw new NavigationFailure("当前为房主，忽略小号离队指令");
                if (current.Leave is not null)
                {
                    await RequireAssignedHostAsync(watch, ct);
                    await ExitCoopAsync(false, ct, panelOpen: true, recheck: RequireAssignedHostAsync);
                    return;

                    async Task RequireAssignedHostAsync(Stopwatch deadline, CancellationToken token)
                    {
                        var host = await ReadProfileUidAsync(new Point(350, RosterAvatarY[0]), token, exitWatch: deadline);
                        if (host is null) throw new NavigationFailure("未能核实当前房主，未离队");
                        if (host != expectedHost) throw new NavigationFailure("当前房主与本车不符，未离队");
                    }
                }
                if (current.Player is > 1 && !opened)
                {
                    ct.ThrowIfCancellationRequested();
                    _game.Press("F2");
                    opened = true;
                }
            }
            previous = observed;
            await Task.Delay(320, ct);
        }
        throw new NavigationFailure("等待小号离队面板或单人世界超时");
    }

    private async Task<bool> ExitCoopAsync(bool host, CancellationToken ct, bool panelOpen = false,
        Func<Stopwatch, CancellationToken, Task>? recheck = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!panelOpen) _game.Press("F2");
        var watch = Stopwatch.StartNew();
        Point? previous = null;
        bool conflictingButton = false;
        bool requested = false, confirmed = false;
        int consecutiveSolo = 0;
        long lastIdentityCheck = 0;
        while (watch.Elapsed < CoopExitWait)
        {
            await Task.Delay(320, ct);
            using var frame = GameVision.CaptureIfAvailable(_game);
            if (watch.Elapsed >= CoopExitWait) break;
            if (frame is null)
            {
                previous = null;
                conflictingButton = false;
                consecutiveSolo = 0;
                continue;
            }
            if (IsMain(frame))
            {
                consecutiveSolo = FindPlayerIndex(frame) == 0 ? consecutiveSolo + 1 : 0;
                if (consecutiveSolo >= 2) return requested;
                previous = null;
                conflictingButton = false;
                continue;
            }
            consecutiveSolo = 0;
            if (!requested)
            {
                var leave = GameVision.Match(frame, _templates["leaveTeam"], CoopExitArea, UiThreshold);
                var solo = GameVision.Match(frame, _templates["kickAll"], CoopExitArea, UiThreshold);
                if ((host ? leave : solo) != null)
                {
                    if (conflictingButton) throw new NavigationFailure("联机面板与队伍身份不符，未退出");
                    conflictingButton = true;
                    previous = null;
                    continue;
                }
                conflictingButton = false;
                var button = host ? solo : leave;
                if (button != null && button == previous)
                {
                    if (recheck is not null && watch.ElapsedMilliseconds - lastIdentityCheck >= 2_500)
                    {
                        await recheck(watch, ct);
                        lastIdentityCheck = watch.ElapsedMilliseconds;
                        previous = null;
                        continue;
                    }
                    ct.ThrowIfCancellationRequested();
                    _game.Click(button.Value.X, button.Value.Y);
                    requested = true;
                    previous = null;
                    watch.Restart();
                }
                else previous = button;
            }
            else if (!confirmed)
            {
                var confirm = GameVision.Match(frame, _templates["confirmKick"], new Rect(720, 510, 845, 365), UiThreshold);
                if (confirm is { } hit)
                {
                    var lines = _game.ReadText(frame, new Rect(465, 270, 990, 310));
                    string text = string.Concat(lines.Select(w => w.Text));
                    if (!(host ? SoloPrompt(text) : LeavePrompt(text)))
                    {
                        previous = null;
                        continue;
                    }
                    if (previous == hit)
                    {
                        ct.ThrowIfCancellationRequested();
                        _game.Click(hit.X, hit.Y);
                        confirmed = true;
                        watch.Restart();
                    }
                }
                previous = confirm;
            }
        }
        throw new NavigationFailure(!requested ? host ? "未找到回到单人模式按钮" : "未找到离开队伍按钮"
            : host && !confirmed ? "无法核实回到单人模式的确认提示" : "等待退出联机并返回单人世界超时");
    }

    internal static bool SoloPrompt(string text)
    {
        var compact = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        return compact.Contains("回到单人模式") || compact.Contains("返回单人模式") ||
               compact.Contains("回到单人世界") || compact.Contains("返回单人世界") ||
               compact.Contains("切换至单人模式");
    }

    internal static bool LeavePrompt(string text)
    {
        var compact = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        return compact.Contains("是否离开队伍") || compact.Contains("确认离开队伍") || compact.Contains("确定离开队伍") ||
               compact.Contains("是否离开当前世界") || compact.Contains("是否退出多人游戏");
    }
}
