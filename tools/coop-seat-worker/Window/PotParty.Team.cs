using System.Diagnostics;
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

    internal async Task PreparePartyAsync(string teamName, string avatar, Action<string> progress, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        teamName = teamName.Trim().Normalize(NormalizationForm.FormC);
        if (!string.IsNullOrWhiteSpace(avatar))
        {
            await SelectActiveAvatarAsync(avatar, progress, ct, teamName);
            return;
        }
        if (teamName.Length == 0) return;
        progress("pots-team");
        if (await VerifyWorldAsync(ct) != 0)
            throw new NavigationFailure("盗罐切换队伍须在单人世界进行");
        await SelectPresetAsync(teamName, progress, ct);
    }

    private async Task SelectPresetAsync(string teamName, Action<string> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _game.Press("L");
        var panel = await WaitForPartyStateAsync(frame => ReadTeamPanel(frame, teamName), "未识别原神队伍配置界面", ct);
        if (panel.Name != teamName)
        {
            progress("pots-team-list");
            ct.ThrowIfCancellationRequested();
            _game.Click(panel.Menu.X, panel.Menu.Y);
            await WaitForPartyStateAsync(FindTeamList, "未识别原神队伍列表", ct);
            await ChoosePresetAsync(teamName, progress, ct);
            panel = await WaitForPartyStateAsync<TeamPanel>(frame =>
                ReadTeamPanel(frame, teamName) is { } target && target.Name == teamName ? target : null,
                "选中后未核实队伍名称", ct);
        }

        // A selected preset and a deployed preset are separate states in the editor.
        // Only click a confirmed, enabled deploy button.
        bool closeEditor = true;
        if (panel.Deploy is { } deploy)
        {
            progress("pots-team-deploy");
            ct.ThrowIfCancellationRequested();
            _game.Click(deploy.X, deploy.Y);
            closeEditor = await WaitForPartyStateAsync<bool>(frame =>
                IsMain(frame) && FindPlayerIndex(frame) == 0 ? false :
                ReadTeamPanel(frame, teamName) is { Deploy: null } ready && ready.Name == teamName ? true : null,
                "未确认指定队伍已出战", ct);
        }

        progress("pots-team-return");
        if (!closeEditor) return; // Two stable solo frames already confirmed the return.
        ct.ThrowIfCancellationRequested();
        _game.Press("Escape");
        if (await VerifyWorldAsync(ct) != 0) throw new NavigationFailure("切换队伍后未确认单人世界");
    }

    private async Task ChoosePresetAsync(string teamName, Action<string> progress, CancellationToken ct)
    {
        // Inspect the visible rows before moving. The drawer opens around the active team.
        string[]? previousPage = null;
        string[]? previousReading = null;
        bool returnedToTop = false;
        bool pagedDown = false;
        bool usedWheel = false;
        var scan = Stopwatch.StartNew();
        var pageAction = new Stopwatch();
        while (scan.Elapsed < TimeSpan.FromSeconds(75))
        {
            await Task.Delay(scan.ElapsedMilliseconds < 5000 ? 120 : 270, ct);
            using var frame = GameVision.CaptureIfAvailable(_game);
            if (frame is null || FindTeamList(frame) is null)
            {
                previousReading = null;
                continue;
            }
            var rows = ReadLines(frame, TeamRowsArea).Where(line => line[0].X is >= 35 and <= 115).ToArray();
            var names = rows.Select(line => $"{Center(line).Y / 12}:{PartyLineText(line)}").ToArray();
            var matches = rows.Where(line => PartyLineText(line) == teamName).ToArray();
            if (matches.Length > 1) throw new NavigationFailure("队伍列表存在同名队伍");
            if (matches.Length == 1)
            {
                var row = Center(matches[0]);
                await Task.Delay(100, ct);
                using var verified = GameVision.CaptureIfAvailable(_game);
                if (verified is null || FindTeamList(verified) is null) continue;
                var verifiedRows = ReadLines(verified, TeamRowsArea)
                    .Where(line => line[0].X is >= 35 and <= 115 && PartyLineText(line) == teamName).ToArray();
                if (verifiedRows.Length != 1 || Math.Abs(Center(verifiedRows[0]).Y - row.Y) > 5)
                    continue;
                progress("pots-team-select");
                ct.ThrowIfCancellationRequested();
                _game.Click(600, Center(verifiedRows[0]).Y);
                Point select = await WaitForPartyStateAsync<Point>(current => FindTeamList(current) is not null
                    ? GameVision.Match(current, PartyAsset("btn_white_confirm"), TeamSelectArea, UiThreshold)
                    : null, "未核实选择队伍按钮", ct);
                ct.ThrowIfCancellationRequested();
                _game.Click(select.X, select.Y);
                return;
            }
            bool stable = previousReading is not null && names.SequenceEqual(previousReading);
            previousReading = names;
            if (!stable || rows.Length == 0) continue;
            ct.ThrowIfCancellationRequested();
            if (!returnedToTop)
            {
                // The top of the scrollbar, away from the row edit and reorder buttons.
                _game.MoveTo(700, 125);
                _game.MouseDown("left");
                try { await Task.Delay(220, ct); }
                finally { _game.MouseUp("left"); }
                returnedToTop = true;
            }
            else
            {
                bool unchanged = names.SequenceEqual(previousPage!);
                if (unchanged && pageAction.Elapsed < TimeSpan.FromMilliseconds(pagedDown ? 2400 : 700)) continue;
                int bottom = Center(rows[^1]).Y;
                if (bottom < 777) break;
                if (unchanged && pagedDown)
                {
                    if (usedWheel) throw new NavigationFailure("管理队伍列表未翻页");
                    _game.MoveTo(220, 485);
                    _game.Wheel(-240);
                    usedWheel = true;
                }
                else
                {
                    // Selecting the last visible row scrolls it into view. No deployment here.
                    _game.Click(350, bottom + 12);
                    pagedDown = true;
                    usedWheel = false;
                }
            }
            previousPage = names;
            previousReading = null;
            pageAction.Restart();
        }
        throw new NavigationFailure("未在原神队伍列表中识别到指定队伍名");
    }

    private Point? FindTeamList(Mat frame) => GameVision.Match(frame, PartyAsset("party_btn_delete"),
        TeamDeleteArea, UiThreshold);

    private readonly record struct TeamPanel(Point Menu, string? Name, Point? Deploy);

    private Point? FindTeamEdit(Mat frame)
    {
        // The translucent team panel picks up the terrain colour. Match the white
        // pencil by luminance so OCR cannot append it to a valid team name.
        var area = new Rect(110, 995, 400, 50);
        using var row = new Mat(frame, area);
        using var gray = new Mat();
        using var pencil = new Mat();
        Cv2.CvtColor(row, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.CvtColor(PartyAsset("TeamEdit"), pencil, ColorConversionCodes.BGR2GRAY);
        return GameVision.Match(gray, pencil, new Rect(0, 0, area.Width, area.Height), 0.75) is { } hit
            ? new Point(hit.X + area.X, hit.Y + area.Y) : null;
    }

    // Remove the background gradient behind the translucent disabled glyph.
    // This path confirms a disabled state only. It cannot authorize a click.
    private bool DisabledDeployIcon(Mat frame)
    {
        static Mat Detail(Mat image)
        {
            using var red = image.ExtractChannel(2);
            using var blur = new Mat();
            Cv2.GaussianBlur(red, blur, new Size(0, 0), 4);
            var detail = new Mat();
            Cv2.AddWeighted(red, 0.5, blur, -0.5, 128, detail);
            return detail;
        }

        using var crop = new Mat(frame, new Rect(1510, 982, 100, 74));
        using var detail = Detail(crop);
        using var ring = Detail(PartyAsset("btn_white_confirm"));
        if (GameVision.Match(detail, ring, new Rect(0, 0, crop.Width, crop.Height), 0.82) is not { } center ||
            center.DistanceTo(new Point(47, 38)) > 4) return false;
        using var icon = new Mat(crop, new Rect(center.X - 19, center.Y - 19, 38, 38));
        Cv2.MeanStdDev(icon, out _, out Scalar contrast);
        return contrast.Val1 < 26;
    }

    private TeamPanel? ReadTeamPanel(Mat frame, string target)
    {
        if (IsMain(frame) || FindTeamList(frame) != null) return null;
        var edit = FindTeamEdit(frame);
        // The pointer can obscure the menu after confirming in the drawer.
        if (GameVision.Match(frame, PartyAsset("party_btn_choose_view"), TeamMenuArea,
            edit.HasValue ? 0.77 : UiThreshold) is not { } menu) return null;

        string? name = null;
        foreach (int height in new[] { 70, 48, 40 })
        {
            var area = new Rect(menu.X + 31, menu.Y - height / 2, 350, height);
            if (area.Bottom > frame.Height) continue;
            var words = _game.ReadText(frame, area)
                .Where(w => Math.Abs(w.Y + w.Height / 2 - menu.Y) < 15 && (edit == null || w.X < edit.Value.X - 14))
                .OrderBy(w => w.X).ToArray();
            if (words.Length != 0 && PartyLineText(words) == target)
            {
                name = target;
                break;
            }
        }
        var deploy = GameVision.Match(frame, PartyAsset("btn_white_confirm"), TeamDeployArea, 0.82);
        if (deploy == null)
            return edit.HasValue && DisabledDeployIcon(frame) ? new(menu, name, null) : null;
        // Normalised correlation also matches the translucent, disabled "已出战" glyph.
        var button = deploy.Value;
        using var icon = new Mat(frame, new Rect(button.X - 19, button.Y - 19, 38, 38));
        Cv2.MeanStdDev(icon, out _, out Scalar contrast);
        if (contrast.Val1 < 26) deploy = null;
        return new(menu, name, deploy);
    }

    internal async Task SelectActiveAvatarAsync(string avatar, Action<string> progress, CancellationToken ct, string fallbackTeam = "", bool retryBlocked = false, Func<Task>? adjustPosition = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        avatar = avatar.Trim().Normalize(NormalizationForm.FormC);
        if (avatar.Length == 0) return;
        try { await ActivateAsync(avatar, progress, ct, fallbackTeam, retryBlocked, adjustPosition); }
        finally
        {
            _portraitModel?.Dispose();
            _portraitModel = null;
        }
    }

    internal static bool CanRetrySwitch(int target, int original, int active, int presses, long elapsed) =>
        target is >= 1 and <= 4 && original is >= 1 and <= 4 && target != original &&
        active == original && presses is >= 1 and < 4 && elapsed >= 630;

    private async Task ActivateAsync(string avatar, Action<string> progress, CancellationToken ct, string fallbackTeam, bool retryBlocked, Func<Task>? adjustPosition)
    {
        progress("pots-avatar");
        string name = avatar switch { "万叶" => "枫原万叶", "少女" => "哥伦比娅", _ => avatar };
        AvatarReading? previous = null;
        int? pressed = null;
        int original = 0, attempts = 0;
        bool refused = false;
        int delay = 0;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < PartyUiWait)
        {
            await Task.Delay(delay, ct);
            ct.ThrowIfCancellationRequested();
            AvatarReading? candidate = null;
            int active = 0;
            using (var frame = GameVision.CaptureIfAvailable(_game))
            {
                // Reuse the same two frames for the solo check and the current lineup.
                if (frame != null && IsMain(frame))
                {
                    int? player = fallbackTeam.Length != 0 ? FindPlayerIndex(frame) : 0;
                    if (player > 0) throw new NavigationFailure("盗罐切换队伍须在单人世界进行");
                    if (player == 0)
                    {
                        candidate = FindAvatar(frame, name);
                        if (retryBlocked && candidate is { Active: false, Slot: > 0 })
                        {
                            _ = ReadPartyRows(frame, out active);
                            if (adjustPosition != null && !refused && pressed == candidate.Value.Slot &&
                                active == original && attempts >= 1)
                            {
                                var words = _game.ReadText(frame, new Rect(630, 157, 660, 128));
                                refused = string.Concat(words.Select(word => word.Text))
                                    .Contains("无法切换目标角色", StringComparison.Ordinal);
                            }
                        }
                    }
                }
            }
            // During the switch, transient lineups cannot authorize another action.
            if (pressed is int slot && candidate != new AvatarReading(slot, true))
            {
                if (!retryBlocked || candidate != new AvatarReading(slot, false) ||
                    !CanRetrySwitch(slot, original, active, attempts, clock.ElapsedMilliseconds))
                    candidate = null;
            }
            if (retryBlocked && clock.ElapsedMilliseconds > 3800) break;
            delay = clock.ElapsedMilliseconds >= 3_000 ? 800 : candidate == null ? 240 : 80;
            if (candidate is { } current && current == previous)
            {
                if (current.Active) return;
                if (current == AvatarReading.Absent)
                {
                    if (fallbackTeam.Length == 0) break;
                    progress("pots-team");
                    await SelectPresetAsync(fallbackTeam, progress, ct);
                    progress("pots-avatar");
                    fallbackTeam = "";
                    previous = null;
                    clock.Restart();
                    continue;
                }
                if (pressed == null || retryBlocked && pressed == current.Slot)
                {
                    if (adjustPosition != null && refused && attempts >= 2)
                    {
                        await adjustPosition();
                        adjustPosition = null;
                        previous = null;
                        clock.Restart();
                        continue; // Recheck both slots after moving before pressing a key.
                    }
                    if (pressed == null) original = active;
                    progress(attempts == 0 ? "pots-avatar-activate" : "pots-avatar-retry");
                    ++attempts;
                    ct.ThrowIfCancellationRequested();
                    _game.Press(current.Slot.ToString(CultureInfo.InvariantCulture));
                    pressed = current.Slot;
                    clock.Restart();
                    candidate = null;
                    delay = 180;
                }
            }
            previous = candidate;
        }
        throw new NavigationFailure(pressed is null ? "未在本机队伍栏识别到指定角色" : "未确认指定角色已出战");
    }

    // A missing reading is inconclusive. Only a fully identified lineup can rule a character out.
    private readonly record struct AvatarReading(int Slot, bool Active)
    {
        public static readonly AvatarReading Absent = new(0, false);
    }

    private int _deployedSlot;

    internal int TravelSlot(Mat frame) => ReadPartyRows(frame, out int slot) != null ? slot : 0;

    internal bool IsTravelSlot(Mat frame, int expected) =>
        expected is >= 1 and <= 4 && TravelSlot(frame) == expected;

    // One snapshot per strategy, not per named row. A missing or ambiguous
    // portrait is not evidence that the named character is absent.
    internal async Task<(string Active, string[] Members)> StrategyPartyAsync(CancellationToken ct)
    {
        string[]? previous = null;
        int previousSlot = 0;
        try
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                if (attempt > 0) await Task.Delay(attempt < 3 ? 80 : 180, ct);
                ct.ThrowIfCancellationRequested();
                using var frame = GameVision.CaptureIfAvailable(_game, fresh: true);
                if (frame == null || !IsMain(frame) || ReadPartyRows(frame, out int active) is not { } rows ||
                    active < 1 || active > rows.Count)
                {
                    previous = null;
                    continue;
                }
                var names = new string[rows.Count];
                foreach (var row in rows)
                    names[row.Slot - 1] = PortraitName(frame, row.Center) ?? "";
                if (attempt >= 2 && names.Contains(""))
                {
                    _portraitNames ??= File.ReadAllLines(Path.Combine(GameVision.Assets, "avatar_side_names.txt"));
                    var lines = ReadLines(frame, AvatarNamesArea).ToArray();
                    foreach (var row in rows.Where(r => names[r.Slot - 1].Length == 0))
                    {
                        var found = lines.Where(line => Math.Abs(Center(line).Y - row.Center.Y) <= 17)
                            .Select(PartyLineText).Where(name => _portraitNames.Contains(name)).ToArray();
                        if (found.Length == 1) names[row.Slot - 1] = found[0];
                    }
                }
                if (names.Any(string.IsNullOrEmpty) || names.Distinct().Count() != names.Length)
                {
                    previous = null;
                    continue;
                }
                if (previousSlot == active && previous != null && previous.SequenceEqual(names))
                {
                    _deployedSlot = active;
                    return (names[active - 1], names);
                }
                previous = names;
                previousSlot = active;
            }
            throw new NavigationFailure("队伍栏角色未能连续确认，已停止简易策略。");
        }
        finally
        {
            _portraitModel?.Dispose();
            _portraitModel = null;
        }
    }

    internal async Task<string> VerifyStrategyAvatarAsync(string current, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using (var frame = GameVision.CaptureIfAvailable(_game))
        {
            if (_deployedSlot > 0 && frame != null && IsMain(frame) &&
                ReadPartyRows(frame, out int slot) != null && slot == _deployedSlot)
                return current;
        }
        // Death can replace the deployed member without a switch input.
        return await DeployedAvatarAsync(ct);
    }

    internal async Task<string> DeployedAvatarAsync(CancellationToken ct)
    {
        // Never silently drop avatar-specific commands when the HUD is still settling.
        string? last = null;
        try
        {
            for (int i = 0; i < 8; ++i)
            {
                if (i != 0) await Task.Delay(i < 3 ? 60 : 150, ct);
                using var frame = GameVision.CaptureIfAvailable(_game, true);
                if (frame == null || !IsMain(frame) || ReadPartyRows(frame, out int slot) is not { } rows ||
                    slot == 0 || rows.SingleOrDefault(r => r.Slot == slot) is not { Slot: > 0 } active)
                {
                    last = null;
                    continue;
                }
                string? current = PortraitName(frame, active.Center);
                if (string.IsNullOrEmpty(current) && i >= 3)
                {
                    var names = ReadLines(frame, AvatarNamesArea)
                        .Where(line => Math.Abs(Center(line).Y - active.Center.Y) <= 17)
                        .Select(PartyLineText).Where(name => _portraitNames?.Contains(name) == true).ToArray();
                    if (names.Length == 1) current = names[0];
                }
                if (!string.IsNullOrEmpty(current) && current == last)
                {
                    _deployedSlot = slot;
                    return current;
                }
                last = current;
            }
            throw new NavigationFailure("未能确认出战角色，无法选择简易策略。");
        }
        finally
        {
            _portraitModel?.Dispose();
            _portraitModel = null;
        }
    }

    private AvatarReading? FindAvatar(Mat frame, string name)
    {
        var rows = ReadPartyRows(frame, out int active);
        if (rows == null) return null;
        int target = 0;
        var unresolved = new HashSet<int>();
        foreach (var row in rows)
        {
            var identified = PortraitName(frame, row.Center);
            if (string.IsNullOrEmpty(identified)) unresolved.Add(row.Slot);
            if (identified != name) continue;
            if (target != 0) return null;
            target = row.Slot;
        }
        if (target != 0) return new(target, target == active);
        if (unresolved.Count == 0) return AvatarReading.Absent;

        var lines = ReadLines(frame, AvatarNamesArea).ToArray();
        var matches = lines.Where(line => PartyLineText(line) == name).ToArray();
        if (matches.Length == 0 && rows.Where(r => unresolved.Contains(r.Slot)).All(row =>
            lines.Count(line => Math.Abs(Center(line).Y - row.Center.Y) <= 17 && PartyLineText(line).Length > 0) == 1))
            return AvatarReading.Absent;
        if (matches.Length != 1) return null;
        int y = Center(matches[0]).Y;
        var match = rows.SingleOrDefault(r => Math.Abs(r.Center.Y - y) <= 17 && unresolved.Contains(r.Slot));
        return match.Slot == 0 ? null : new(match.Slot, match.Slot == active);
    }

    private string? PortraitName(Mat frame, Point index)
    {
        // The model's 64x64 RGB input and class order are paired with avatar_side_names.txt.
        // It is loaded only while preparing a requested avatar, never in the navigation loop.
        using var side = new Mat(frame, new Rect(index.X - 99, index.Y - 55, 82, 82));
        if (Cv2.Mean(side).Val0 < 1) return null;
#if !CAPTURE_TEST
        if (SharedCompute.Current is { } shared) return shared.Portrait(side);
#endif
        _portraitNames ??= File.ReadAllLines(Path.Combine(GameVision.Assets, "avatar_side_names.txt"));
        _portraitModel ??= OpenCvSharp.Dnn.CvDnn.ReadNetFromOnnx(
            File.ReadAllBytes(Path.Combine(GameVision.Assets, "avatar_side_classify_sim.onnx")))
            ?? throw new NavigationFailure("无法加载角色侧头像模型");
        return ClassifyPortrait(_portraitModel, _portraitNames, side);
    }

    internal static string? ClassifyPortrait(OpenCvSharp.Dnn.Net model, string[] names, Mat side)
    {
        using var blob = OpenCvSharp.Dnn.CvDnn.BlobFromImage(side, 1.0 / 255, new Size(64, 64), swapRB: true);
        model.SetInput(blob);
        using var scores = model.Forward();
        if (scores.Rows != 1 || scores.Cols != names.Length)
            throw new NavigationFailure("角色侧头像模型与名称表不匹配");
        Cv2.MinMaxLoc(scores, out _, out double confidence, out _, out Point best);
        return confidence >= 0.85 ? names[best.X] : null;
    }

    private OpenCvSharp.Dnn.Net? _portraitModel;
    private string[]? _portraitNames;

    private Mat PartyAsset(string name)
    {
        if (!_templates.TryGetValue(name, out var template))
            _templates.Add(name, template = GameVision.Load("RecognitionObject", name + ".png"));
        return template;
    }

    private async Task<T> WaitForPartyStateAsync<T>(Func<Mat, T?> find, string error, CancellationToken ct) where T : struct
        => await WaitForCoopUiAsync(find, PartyUiWait, ct, partyEditor: true).ConfigureAwait(false) ?? throw new NavigationFailure(error);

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
