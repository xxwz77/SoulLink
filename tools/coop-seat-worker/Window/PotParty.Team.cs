using System.Globalization;
using System.Text;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class PotParty
{
    private static readonly Rect TeamMenuArea = new(0, 960, 275, 120);
    private static readonly Rect TeamDeleteArea = new(480, 960, 960, 120);
    private static readonly Rect TeamRowsArea = new(25, 120, 440, 810);
    private static readonly Rect TeamSelectArea = new(0, 925, 480, 155);
    private static readonly Rect TeamDeployArea = new(1440, 925, 480, 155);
    private static readonly Rect AvatarNamesArea = new(1490, 140, 315, 630);

    internal async Task SelectTeamAsync(string teamName, string avatar, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        teamName = teamName.Trim().Normalize(NormalizationForm.FormC);
        if (await VerifyWorldAsync(ct) != 0)
            throw new NavigationFailure("盗罐切换队伍须在单人世界进行");

        if (teamName.Length != 0)
            await SelectPresetAsync(teamName, ct);
        await SelectActiveAvatarAsync(avatar, ct);
    }

    private async Task SelectPresetAsync(string teamName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _game.Press("L");
        Point menu = await WaitForPartyPointAsync(FindTeamMenu, "未识别原神队伍配置界面", ct);
        using var panel = _game.Capture();
        if (FindTeamMenu(panel) != menu) throw new NavigationFailure("队伍配置界面已变化");
        if (!HasTeamName(panel, menu, teamName))
        {
            ct.ThrowIfCancellationRequested();
            _game.Click(menu.X, menu.Y);
            await WaitForPartyPointAsync(FindTeamList, "未识别原神队伍列表", ct);
            await ChoosePresetAsync(teamName, ct);

            Point deploy = await WaitForPartyPointAsync(frame =>
                FindTeamMenu(frame) is { } current && HasTeamName(frame, current, teamName)
                    ? GameVision.Match(frame, PartyAsset("btn_white_confirm"), TeamDeployArea, UiThreshold)
                    : null, "未核实所选队伍和出战按钮", ct);
            ct.ThrowIfCancellationRequested();
            _game.Click(deploy.X, deploy.Y);

            await WaitForPartyPointAsync(frame =>
                FindTeamMenu(frame) is { } current && HasTeamName(frame, current, teamName)
                    && GameVision.Match(frame, PartyAsset("btn_white_confirm"), TeamDeployArea, UiThreshold) is null
                    ? current : null, "未确认指定队伍已出战", ct);
        }

        ct.ThrowIfCancellationRequested();
        _game.Press("Escape");
        await _game.ReturnMainAsync(ct);
        if (await VerifyWorldAsync(ct) != 0) throw new NavigationFailure("切换队伍后未确认单人世界");
    }

    private async Task ChoosePresetAsync(string teamName, CancellationToken ct)
    {
        // The list is at the left of the party editor. Retain overlap when paging.
        _game.MoveTo(600, 485);
        _game.Wheel(2400);
        string[] previous = [];
        bool clickedLastRow = false;
        for (int i = 0; i < 22; ++i)
        {
            await Task.Delay(360, ct);
            using var frame = _game.Capture();
            if (FindTeamList(frame) is null) throw new NavigationFailure("队伍列表已关闭");
            var rows = ReadLines(frame, TeamRowsArea).Where(line => line[0].X is >= 35 and <= 115).ToArray();
            var names = rows.Select(PartyLineText).ToArray();
            var matches = rows.Where(line => PartyLineText(line) == teamName).ToArray();
            if (matches.Length > 1) throw new NavigationFailure("队伍列表存在同名队伍");
            if (matches.Length == 1)
            {
                var row = Center(matches[0]);
                await Task.Delay(180, ct);
                using var verified = _game.Capture();
                var verifiedRows = ReadLines(verified, TeamRowsArea)
                    .Where(line => line[0].X is >= 35 and <= 115 && PartyLineText(line) == teamName).ToArray();
                if (FindTeamList(verified) is null || verifiedRows.Length != 1
                    || Math.Abs(Center(verifiedRows[0]).Y - row.Y) > 5)
                    continue;
                ct.ThrowIfCancellationRequested();
                _game.Click(600, Center(verifiedRows[0]).Y);
                Point select = await WaitForPartyPointAsync(current => FindTeamList(current) is not null
                    ? GameVision.Match(current, PartyAsset("btn_white_confirm"), TeamSelectArea, UiThreshold)
                    : null, "未核实选择队伍按钮", ct);
                ct.ThrowIfCancellationRequested();
                _game.Click(select.X, select.Y);
                return;
            }
            if (rows.Length == 0) break;
            if (names.SequenceEqual(previous))
            {
                var last = Center(rows[^1]);
                if (clickedLastRow || last.Y < 775) break;
                ct.ThrowIfCancellationRequested();
                _game.Click(600, last.Y);
                clickedLastRow = true;
                continue;
            }
            previous = names;
            clickedLastRow = false;
            ct.ThrowIfCancellationRequested();
            _game.Wheel(-120);
        }
        throw new NavigationFailure("未在原神队伍列表中识别到指定队伍名");
    }

    private Point? FindTeamMenu(Mat frame) => !IsMain(frame) && FindTeamList(frame) is null
        ? GameVision.Match(frame, PartyAsset("party_btn_choose_view"), TeamMenuArea, UiThreshold) : null;

    private Point? FindTeamList(Mat frame) => GameVision.Match(frame, PartyAsset("party_btn_delete"),
        TeamDeleteArea, UiThreshold);

    private bool HasTeamName(Mat frame, Point menu, string name)
    {
        var area = new Rect(menu.X + 19, menu.Y - 22, 375, Math.Min(44, frame.Height - menu.Y + 22));
        var lines = ReadLines(frame, area).ToArray();
        return lines.Length == 1 && PartyLineText(lines[0]) == name;
    }

    internal async Task SelectActiveAvatarAsync(string avatar, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        avatar = avatar.Trim().Normalize(NormalizationForm.FormC);
        if (avatar.Length == 0) throw new ArgumentException("缺少盗罐角色名。", nameof(avatar));
        string name = avatar switch { "万叶" => "枫原万叶", "少女" => "哥伦比娅", _ => avatar };
        (int? Slot, bool Active)? previous = null;
        int? pressed = null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 6_000)
        {
            await Task.Delay(240, ct);
            using var frame = GameVision.CaptureIfAvailable(_game);
            var candidate = frame is not null ? FindAvatar(frame, name) : null;
            if (candidate is { } current && current == previous)
            {
                if (current.Active) return;
                if (pressed is null && current.Slot is int slot)
                {
                    ct.ThrowIfCancellationRequested();
                    _game.Press(slot.ToString(CultureInfo.InvariantCulture));
                    pressed = slot;
                    candidate = null;
                }
            }
            previous = candidate;
        }
        throw new NavigationFailure(pressed is null ? "未在本机队伍栏识别到指定角色" : "未确认指定角色已出战");
    }

    private (int? Slot, bool Active)? FindAvatar(Mat frame, string name)
    {
        if (!IsMain(frame)) return null;
        var lines = ReadLines(frame, AvatarNamesArea).Where(line => PartyLineText(line) == name).ToArray();
        if (lines.Length == 0) return null;
        var indices = new Rect(1855, 166, 35, 581);
        var readings = Enumerable.Range(1, 4).Select(slot =>
        {
            var hit = GameVision.Match(frame, PartyAsset($"index_{slot}"), indices, 0.9, out var score);
            return (Slot: slot, Hit: hit, Score: score);
        }).OrderByDescending(hit => hit.Score).ToArray();
        var best = readings[0];
        if (best.Hit is { } activeIndex && best.Score - readings[1].Score > 0.025)
        {
            int capacity = _round?.Members.Count switch
            {
                2 => 2,
                3 => _round.Self == _round.Host ? 2 : 1,
                4 => 1,
                _ => 4
            };
            var matches = Enumerable.Range(1, capacity).Where(slot => lines.Any(line =>
                Math.Abs(Center(line).Y - activeIndex.Y - 96 * (slot - best.Slot)) <= 33)).ToArray();
            return matches.Length == 1 ? (matches[0], matches[0] == best.Slot) : null;
        }
        if (lines.Length != 1) return null;
        var arrowArea = new Rect(1660, Center(lines[0]).Y - 23, 99, 47);
        using var crop = new Mat(frame, arrowArea);
        using var filtered = new Mat();
        Cv2.InRange(crop, Scalar.All(200), Scalar.All(255), filtered);
        using var arrow = new Mat();
        Cv2.CvtColor(PartyAsset("current_avatar_threshold"), arrow, ColorConversionCodes.BGR2GRAY);
        bool active = GameVision.Match(filtered, arrow, new Rect(0, 0, filtered.Width, filtered.Height), 0.91) is not null;
        return active ? (null, true) : null;
    }

    private Mat PartyAsset(string name)
    {
        if (!_templates.TryGetValue(name, out var template))
            _templates.Add(name, template = GameVision.Load("RecognitionObject", name + ".png"));
        return template;
    }

    private async Task<Point> WaitForPartyPointAsync(Func<Mat, Point?> find, string error, CancellationToken ct)
    {
        Point? previous = null;
        for (int i = 0; i < 16; ++i)
        {
            await Task.Delay(300, ct);
            using var frame = GameVision.CaptureIfAvailable(_game);
            var current = frame is not null ? find(frame) : null;
            if (current is { } point && current == previous) return point;
            previous = current;
        }
        throw new NavigationFailure(error);
    }

    private static Point Center(OcrWord[] line) => new(
        (line[0].X + line[^1].X + line[^1].Width) / 2,
        (int)line.Average(word => word.Y + word.Height / 2));

    private static string PartyLineText(OcrWord[] line)
    {
        var text = new StringBuilder();
        for (int i = 0; i < line.Length; ++i)
        {
            if (i > 0 && line[i].X - line[i - 1].X - line[i - 1].Width > Math.Max(4, line[i].Height / 4))
                text.Append(' ');
            text.Append(line[i].Text);
        }
        return text.ToString().Trim().Normalize(NormalizationForm.FormC);
    }
}
