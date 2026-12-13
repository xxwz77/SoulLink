using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class PotParty : IDisposable
{
    private const double UiThreshold = 0.86;
    private static readonly Rect UidInputArea = new(90, 70, 1320, 102);
    private static readonly Rect SearchArea = new(1450, 75, 350, 114);
    private static readonly Rect ApplyArea = new(1320, 178, 445, 735);
    private static readonly Rect FIconArea = new(1090, 325, 67, 430);
    private static readonly Rect WorldCountArea = new(560, 40, 800, 129);
    private static readonly Rect ProfileArea = new(32, 52, 840, 685);
    private static readonly Rect ProfileUidArea = new(32, 52, 840, 335);
    private static readonly int[] RosterAvatarY = [222, 345, 468, 592];
    private readonly IGameWindow _game;
    private readonly Dictionary<string, Mat> _templates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Mat> _items = new(StringComparer.Ordinal);
    private bool _disposed;

    public PotParty(IGameWindow game)
    {
        _game = game;
        try
        {
            foreach (string name in new[] { "enterUID", "search", "requestEnter",
                "leaveTeam", "kickButton", "kickAll", "confirmKick", "0P", "1P", "2P", "3P", "4P",
                "不允许加入", "直接加入", "确认后可加入", "设置确认后可加入" })
                _templates.Add(name, GameVision.Load("RecognitionObject", name + ".png"));
            _templates.Add("F", GameVision.Load("F_Dialogue.png"));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public async Task<bool> VerifySoloAsync(CancellationToken ct, Action<string>? progress = null,
        bool checkControl = false)
    {
        var player = await VerifyWorldAsync(ct);
        bool exited = false;
        if (player != 0)
        {
            progress?.Invoke(player == 1 ? "房主回到单人模式" : "离开联机队伍");
            exited = await ExitCoopAsync(player == 1, ct);
            await RequireSoloAsync();
        }
        if (checkControl || player != 0)
        {
            progress?.Invoke("检查世界权限");
            var changed = await VerifyControlAsync(true, progress, ct);
            await RequireSoloAsync();
            if (changed)
            {
                progress?.Invoke("重新打开 F2 核实世界权限");
                await VerifyControlAsync(false, progress, ct);
                await RequireSoloAsync();
            }
            progress?.Invoke("已确认世界权限为确认后可加入");
        }
        return exited;

        async Task RequireSoloAsync()
        {
            progress?.Invoke("重新核对单人世界");
            if (await VerifyWorldAsync(ct, player != 0 ? CoopExitWait : null) != 0)
                throw new NavigationFailure("准备期间仍处于联机世界");
        }
    }

    private async Task<int> VerifyWorldAsync(CancellationToken ct, TimeSpan? limit = null)
    {
        int? previous = null;
        bool sawWorld = false;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < (limit ?? TimeSpan.FromSeconds(8)))
        {
            ct.ThrowIfCancellationRequested();
            using var frame = GameVision.CaptureIfAvailable(_game);
            int? player = null;
            if (frame is not null && IsMain(frame))
            {
                sawWorld = true;
                player = FindPlayerIndex(frame);
            }
            if (player.HasValue && player == previous) return player.Value;
            previous = player;
            await Task.Delay(350, ct);
        }
        throw new NavigationFailure(sawWorld ? "队伍标识不稳定或有冲突" : "未稳定识别原神主界面");
    }

    public async Task AssembleAsync(string selfUid, string hostUid, string[] memberUids, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var expected = memberUids.ToHashSet(StringComparer.Ordinal);
        if (expected.Count is < 2 or > 4 || expected.Count != memberUids.Length
            || !expected.Contains(hostUid) || !expected.Contains(selfUid) || expected.Any(uid => !IsUid(uid)))
            throw new ArgumentException("联机名单必须包含当前账户、房主及全部成员的唯一 UID。");

        await VerifyRoundAccountAsync(selfUid, ct).ConfigureAwait(false);
        if (await VerifyWorldAsync(ct).ConfigureAwait(false) != 0)
            throw new NavigationFailure("盗罐联机须从单人世界开始");
        bool isHost = selfUid == hostUid;
        if (isHost)
        {
            bool changed = await VerifyControlAsync(true, null, ct).ConfigureAwait(false);
            if (await VerifyWorldAsync(ct).ConfigureAwait(false) != 0)
                throw new NavigationFailure("核对世界权限期间本机进入了其他联机状态");
            if (changed)
            {
                await VerifyControlAsync(false, null, ct).ConfigureAwait(false);
                if (await VerifyWorldAsync(ct).ConfigureAwait(false) != 0)
                    throw new NavigationFailure("复核世界权限时本机已不在单人世界");
            }
        }

        var round = new PartyRound(selfUid, hostUid, expected);
        _round = round;
        var present = new HashSet<string>(StringComparer.Ordinal) { selfUid };
        var accepted = new Dictionary<string, long>(StringComparer.Ordinal);
        var started = Stopwatch.GetTimestamp();
        long lastProbe = 0;
        long lastRequest = 0;
        bool unverifiedApplicant = false;

        while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromMinutes(2))
        {
            ct.ThrowIfCancellationRequested();
            using var frame = _game.Capture();
            if (isHost && FindJoinRequest(frame) is { } request)
            {
                if (present.Count < expected.Count && !ClaimPending(accepted, present))
                {
                    var member = await ReadApplicantAsync(frame, request, ct).ConfigureAwait(false);
                    unverifiedApplicant |= member is null;
                    if (member is { } applicant && expected.Contains(applicant.Uid) && !present.Contains(applicant.Uid))
                    {
                        using var current = _game.Capture();
                        if (SameJoinRequest(frame, current, request) && (applicant.FromCard
                            ? JoinCardUid(current) == applicant.Uid
                            : JoinSeconds(current) is { } seconds && seconds >= 1 && seconds <= applicant.Seconds))
                        {
                            ct.ThrowIfCancellationRequested();
                            _game.Click(request.X, request.Y);
                            accepted[applicant.Uid] = Stopwatch.GetTimestamp();
                            await Task.Delay(1000, ct).ConfigureAwait(false);
                            continue;
                        }
                    }
                }
                await Task.Delay(550, ct).ConfigureAwait(false);
                continue;
            }
            if (!IsMain(frame))
            {
                await Task.Delay(350, ct).ConfigureAwait(false);
                continue;
            }

            int? player = FindPlayerIndex(frame);
            if (player is > 0 && (isHost ? player == 1 : player > 1)
                && (lastProbe == 0 || Stopwatch.GetElapsedTime(lastProbe) >= TimeSpan.FromSeconds(4)))
            {
                lastProbe = Stopwatch.GetTimestamp();
                var roster = await ReadRosterAsync(round, player.Value, requireFull: !isHost, panelOpen: false, ct)
                    .ConfigureAwait(false);
                if (roster is not null)
                {
                    if (roster.SetEquals(expected)) return;
                    present = roster;
                }
            }
            else if (player is 0 && !isHost
                && (lastRequest == 0 || Stopwatch.GetElapsedTime(lastRequest) >= TimeSpan.FromSeconds(14)))
            {
                lastRequest = Stopwatch.GetTimestamp();
                await RequestHostAsync(hostUid, ct).ConfigureAwait(false);
            }
            else if (player is > 0 && (isHost ? player != 1 : player == 1))
                throw new InvalidOperationException("当前原神联机身份与本次房主配置不一致。");
            else if (isHost && (player is 0 or 1)
                && (lastRequest == 0 || Stopwatch.GetElapsedTime(lastRequest) >= TimeSpan.FromSeconds(1)))
            {
                if (player == 0) present.IntersectWith([selfUid]);
                lastRequest = Stopwatch.GetTimestamp();
                ct.ThrowIfCancellationRequested();
                _game.Press("Y");
            }

            await Task.Delay(450, ct).ConfigureAwait(false);
        }
        throw new TimeoutException(isHost
            ? unverifiedApplicant ? "等待联机队伍超时。无法核验申请者 UID，未自动接受该申请。" : "等待指定 UID 的联机队伍超时。"
            : "未能加入指定房主，或未能在联机队伍内核实完整名单。");
    }

    private async Task RequestHostAsync(string hostUid, CancellationToken ct)
    {
        _game.Press("F2");
        await Task.Delay(700, ct).ConfigureAwait(false);
        using var screen = _game.Capture();
        var input = GameVision.Match(screen, _templates["enterUID"], UidInputArea, UiThreshold);
        var search = GameVision.Match(screen, _templates["search"], SearchArea, UiThreshold);
        if (input is null || search is null || IsMain(screen))
        {
            await _game.ReturnMainAsync(ct).ConfigureAwait(false);
            return;
        }

        _game.Click(input.Value.X, input.Value.Y);
        _game.KeyDown("Ctrl");
        try { _game.Press("A"); }
        finally { _game.KeyUp("Ctrl"); }
        _game.InputText(hostUid);
        await Task.Delay(250, ct).ConfigureAwait(false);
        using var typed = _game.Capture();
        if (!ReadDigits(typed, UidInputArea).SetEquals([hostUid]))
        {
            await _game.ReturnMainAsync(ct).ConfigureAwait(false);
            return;
        }

        _game.Click(search.Value.X, search.Value.Y);
        await Task.Delay(900, ct).ConfigureAwait(false);
        using var result = _game.Capture();
        var apply = GameVision.Match(result, _templates["requestEnter"], ApplyArea, UiThreshold);
        if (apply is { Y: < 310 } && !IsMain(result) && ReadDigits(result, UidInputArea).SetEquals([hostUid]))
        {
            var otherRows = new Rect(ApplyArea.X, 310, ApplyArea.Width, ApplyArea.Bottom - 310);
            if (GameVision.Match(result, _templates["requestEnter"], otherRows, UiThreshold) is null)
            {
                var verified = await ReadProfileUidAsync(new Point(350, apply.Value.Y), ct).ConfigureAwait(false);
                if (verified != hostUid)
                {
                    await _game.ReturnMainAsync(ct).ConfigureAwait(false);
                    if (verified is not null) throw new InvalidOperationException("搜索结果的原神资料与指定房主 UID 不符。");
                    return;
                }
                using var verifiedScreen = _game.Capture();
                var currentApply = GameVision.Match(verifiedScreen, _templates["requestEnter"], ApplyArea, UiThreshold);
                if (currentApply == apply && ReadDigits(verifiedScreen, UidInputArea).SetEquals([hostUid]))
                    _game.Click(apply.Value.X, apply.Value.Y);
            }
        }

        // Closing the search screen leaves the submitted join request active while the game loads.
        await Task.Delay(550, ct).ConfigureAwait(false);
        using var after = _game.Capture();
        if (!IsMain(after) && GameVision.Match(after, _templates["search"], SearchArea, UiThreshold) is not null)
            await _game.ReturnMainAsync(ct).ConfigureAwait(false);
    }

    private async Task<HashSet<string>?> ReadRosterAsync(PartyRound round, int selfIndex,
        bool requireFull, bool panelOpen, CancellationToken ct, Stopwatch? recheckWatch = null)
    {
        bool isHost = round.Self == round.Host;
        ct.ThrowIfCancellationRequested();
        var exitWatch = recheckWatch ?? (panelOpen ? Stopwatch.StartNew() : null);
        if (recheckWatch is null)
        {
            _game.Press("F2");
            await Task.Delay(650, ct).ConfigureAwait(false);
        }
        int? count = await ObserveRosterCountAsync(isHost, exitWatch, ct).ConfigureAwait(false);
        if (count > round.Members.Count)
            throw new InvalidOperationException("当前原神队伍人数超出联机授权名单。");
        if (count is null || (requireFull && count != round.Members.Count) || selfIndex > count)
        {
            await CloseRosterAsync(ct).ConfigureAwait(false);
            return null;
        }
        int memberCount = count.Value;

        var players = new HashSet<string>(StringComparer.Ordinal) { round.Self };
        for (int i = 1; i <= memberCount; i++)
        {
            if (i == selfIndex) continue;
            var uid = await ReadProfileUidAsync(new Point(350, RosterAvatarY[i - 1]), ct, exitWatch: exitWatch).ConfigureAwait(false);
            if (uid is null)
            {
                await CloseRosterAsync(ct).ConfigureAwait(false);
                return null;
            }
            if ((i == 1 && uid != round.Host) || !round.Members.Contains(uid) || !players.Add(uid))
                throw new InvalidOperationException("当前原神队伍与联机授权名单不一致。");

            if (await ObserveRosterCountAsync(isHost, exitWatch, ct).ConfigureAwait(false) != memberCount)
            {
                await CloseRosterAsync(ct).ConfigureAwait(false);
                return null;
            }
        }

        if (!panelOpen) await CloseRosterAsync(ct).ConfigureAwait(false);
        return players;
    }

    private async Task<int?> ObserveRosterCountAsync(bool host, Stopwatch? exitWatch, CancellationToken ct)
    {
        do
        {
            ct.ThrowIfCancellationRequested();
            using var frame = GameVision.CaptureIfAvailable(_game);
            if (frame is not null)
            {
                if (FindJoinRequest(frame) is not null || IsMain(frame)) return null;
                if (FindRosterCount(frame, host) is { } count) return count;
            }
            if (exitWatch is not null) await Task.Delay(400, ct).ConfigureAwait(false);
        }
        while (exitWatch?.Elapsed < CoopExitWait);
        if (exitWatch is not null) throw new NavigationFailure("等待联机名单画面超时，未退出队伍");
        return null;
    }

    private async Task CloseRosterAsync(CancellationToken ct)
    {
        // A join request can appear while the roster is opening, and is handled by the host loop.
        using var frame = GameVision.CaptureIfAvailable(_game);
        if (frame is null || !IsMain(frame) && FindJoinRequest(frame) is null)
            await _game.ReturnMainAsync(ct).ConfigureAwait(false);
    }

    private int? FindRosterCount(Mat frame, bool isHost)
    {
        var sidebar = new Rect(1350, 225, 550, 835);
        string template = isHost ? "kickAll" : "leaveTeam";
        if (IsMain(frame) || GameVision.Match(frame, _templates[template], sidebar, UiThreshold) is null) return null;
        string header = string.Join("", _game.ReadText(frame, WorldCountArea).Select(word => word.Text)).Normalize(NormalizationForm.FormKC);
        var counts = Regex.Matches(header, @"(?<![0-9])([1-4])\s*/\s*4(?![0-9])");
        if (counts.Count == 1) return counts[0].Groups[1].Value[0] - '0';
        if (!isHost || counts.Count > 1) return null;

        // The room host sees one red kick button beside each guest in the F2 roster.
        int memberCount = 1;
        for (int i = 1; i < RosterAvatarY.Length; i++)
        {
            var area = new Rect(1350, RosterAvatarY[i] - 60, 550, 120);
            if (GameVision.Match(frame, _templates["kickButton"], area, UiThreshold) is null) continue;
            if (memberCount != i) return null;
            memberCount++;
        }
        return memberCount;
    }

    private async Task<string?> ReadProfileUidAsync(Point avatar, CancellationToken ct, bool allowDirectProfile = false,
        Stopwatch? exitWatch = null)
    {
        ct.ThrowIfCancellationRequested();
        if (exitWatch?.Elapsed >= CoopExitWait) return null;
        _game.Click(avatar.X, avatar.Y);
        await Task.Delay(300, ct).ConfigureAwait(false);
        var menuArea = new Rect(285, Math.Max(90, avatar.Y - 95), 670, 315);
        Point? optionCenter = null;
        string? uid = null;
        do
        {
            using var menu = exitWatch is null ? _game.Capture() : GameVision.CaptureIfAvailable(_game);
            if (menu is not null)
            {
                if (allowDirectProfile && ProfileUid(menu) is { } directUid)
                {
                    uid = directUid;
                    break;
                }
                var options = ReadLines(menu, menuArea).Where(line =>
                    string.Concat(line.Select(word => word.Text)).Normalize(NormalizationForm.FormKC)
                        is "查看资料" or "查看信息" or "查看详情" or "CheckInformation").ToArray();
                if (options.Length == 1)
                {
                    var option = options[0];
                    optionCenter = new Point((option[0].X + option[^1].X + option[^1].Width) / 2,
                        option[0].Y + option[0].Height / 2);
                    break;
                }
            }
            if (exitWatch is not null) await Task.Delay(400, ct).ConfigureAwait(false);
        }
        while (exitWatch?.Elapsed < CoopExitWait);

        if (optionCenter is Point center && (exitWatch is null || exitWatch.Elapsed < CoopExitWait))
        {
            ct.ThrowIfCancellationRequested();
            _game.Click(center.X, center.Y);
            await Task.Delay(450, ct).ConfigureAwait(false);
            do
            {
                using var profile = exitWatch is null ? _game.Capture() : GameVision.CaptureIfAvailable(_game);
                if (profile is not null && (uid = ProfileUid(profile)) is not null) break;
                if (exitWatch is not null) await Task.Delay(400, ct).ConfigureAwait(false);
            }
            while (exitWatch?.Elapsed < CoopExitWait);
        }
        if (uid is null || exitWatch?.Elapsed >= CoopExitWait) return null;
        ct.ThrowIfCancellationRequested();
        _game.Press("Escape");
        await Task.Delay(400, ct).ConfigureAwait(false);
        return uid;
    }

    private string? ProfileUid(Mat profile)
    {
        var labels = string.Concat(_game.ReadText(profile, ProfileArea).Select(word => word.Text))
            .Normalize(NormalizationForm.FormKC);
        if (!labels.Contains("冒险等阶", StringComparison.Ordinal) || !labels.Contains("世界等级", StringComparison.Ordinal))
            return null;
        var uids = ReadUids(profile, ProfileUidArea);
        return uids.Count == 1 ? uids.Single() : null;
    }

    private readonly GameHud _hud = new();
    private bool IsMain(Mat frame) => _hud.Visible(frame);


    private int? FindPlayerIndex(Mat frame)
    {
        var area = new Rect(195, 8, 415, 74);
        var matches = Enumerable.Range(0, 5).Where(i =>
            GameVision.Match(frame, _templates[$"{i}P"], area, 0.94) is not null).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private HashSet<string> ReadUids(Mat frame, Rect area) => ReadNumbers(frame, area,
        @"(?<![A-Za-z0-9])U\s*I\s*D\s*[:：]?\s*(?<uid>[0-9](?:\s*[0-9]){8,9})(?!\s*[0-9])");

    private HashSet<string> ReadDigits(Mat frame, Rect area) => ReadNumbers(frame, area,
        @"(?<![A-Za-z0-9])(?<uid>[0-9](?:\s*[0-9]){8,9})(?!\s*[0-9])");

    private HashSet<string> ReadNumbers(Mat frame, Rect area, string pattern)
    {
        var output = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in ReadLines(frame, area))
        {
            var text = string.Join(" ", line.Select(word => word.Text)).Normalize(NormalizationForm.FormKC);
            foreach (Match match in Regex.Matches(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                var uid = new string(match.Groups["uid"].Value.Where(char.IsAsciiDigit).ToArray());
                if (IsUid(uid)) output.Add(uid);
            }
        }
        return output;
    }

    private IEnumerable<OcrWord[]> ReadLines(Mat frame, Rect area)
    {
        var words = _game.ReadText(frame, area);
        while (words.Count > 0)
        {
            int y = words.Min(word => word.Y + word.Height / 2);
            var line = words.Where(word => Math.Abs(word.Y + word.Height / 2 - y) <= 11).OrderBy(word => word.X).ToArray();
            words = words.Except(line).ToArray();
            yield return line;
        }
    }

    private static bool IsUid(string uid) => uid.Length is 9 or 10 && uid.All(char.IsAsciiDigit);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hud.Dispose();
        foreach (var template in _templates.Values) template.Dispose();
        foreach (var item in _items.Values) item.Dispose();
    }
}
