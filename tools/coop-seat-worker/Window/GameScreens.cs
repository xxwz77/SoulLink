using System.Text.RegularExpressions;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Classify only at task boundaries and on recovery, never on a background timer.
internal sealed class GameScreens : IDisposable
{
    private readonly GameHud _hud = new();
    private readonly GameTemplates _map = new(AppContext.BaseDirectory);
    private readonly Dictionary<string, Mat> _images = new();

    private bool Has(Mat frame, string name, Rect area, double threshold = 0.86)
    {
        if (name == "MapCloseButtonWhite" && area.X == GameTemplates.MapClose.X)
            return _map.Find(frame, "MapCloseButtonWhite.png", GameTemplates.MapClose, minimum: 0.85) != null;
        return GameVision.Match(frame, Image(name), area, threshold) is not null;
    }

    private Mat Image(string name)
    {
        if (!_images.TryGetValue(name, out var image))
            _images[name] = image = GameVision.Load("RecognitionObject", name + ".png");
        return image;
    }

    private static readonly Regex RemoteLoginMessage = new(
        @"(?:账号|帐号|账户|您|你)(?:已经|已)?(?:在(?:其他|其它|另一台)(?:设备|终端|客户端|电脑|手机|地点|地方)上?|在别处|在异地|异地)(?:已经|已)?登[录陆入](?:了)?(?=$|[，。！,.!（(]|请|被迫|已下线)",
        RegexOptions.CultureInvariant);
    private static readonly string[] RemoteLoginExclusions =
        ["未登录", "没有登录", "登录失败", "尝试登录", "并非", "不是", "未发生", "没有发生", "未发现",
         "疑似", "可能", "是否", "如果", "如若", "避免", "请勿", "验证码", "安全验证", "完成验证", "扫码", "输入密码", "资源更新"];

    internal bool ReadRemoteLoginPrompt(IGameFrame game, Mat frame, out Point? confirmation)
    {
        confirmation = null;
        if (!Has(frame, "prompt_dialog_left_bottom_star", new Rect(0, 540, 960, 540), 0.84))
            return false;
        string message = CompactText(game.ReadText(frame, new Rect(430, 205, 1060, 385)));
        // The disconnect dialog has a distinct title and body. Do not accept a bare disconnect
        // or an unrelated warning that mentions duplicate logins.
        if (RemoteLoginExclusions.Any(message.Contains) ||
            (message != "连接已断开账号在另一处重复登录" && !RemoteLoginMessage.IsMatch(message))) return false;

        var buttons = new Rect(460, 590, 1000, 335);
        if (Has(frame, "btn_white_cancel", buttons) || Has(frame, "btn_black_cancel", buttons)) return true;

        var words = game.ReadText(frame, buttons).OrderBy(word => word.X).ToArray();
        if (CompactText(words) is not ("确定" or "确认" or "重新登录" or "重新登陆")) return true;

        int x = (words[0].X + words[^1].X + words[^1].Width) / 2;
        int y = words[0].Y + words[0].Height / 2;
        if (Math.Abs(x - 960) > 45 || y is < 610 or > 895 ||
            words.Any(word => Math.Abs(word.Y - words[0].Y) > 12)) return true;

        var label = new Point(x, y);
        if (HasSingleConfirmation(frame, buttons, label)) confirmation = label;
        return true;
    }

    private bool HasSingleConfirmation(Mat frame, Rect buttons, Point label)
    {
        // The 42px glyph can be centred 158px left of the label. Search the full footer,
        // then bind its only complete confirmation glyph to the centred line of text.
        using var footer = new Mat(frame, buttons);
        using var scores = new Mat();
        bool found = false;
        foreach (string name in new[] { "btn_white_confirm", "btn_black_confirm" })
        {
            var icon = Image(name);
            Cv2.MatchTemplate(footer, icon, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out var best, out _, out var hit);
            if (!double.IsFinite(best)) return false;
            if (best < 0.86) continue;
            var x = buttons.X + hit.X + icon.Width / 2;
            var y = buttons.Y + hit.Y + icon.Height / 2;
            if (found || x >= label.X || label.X - x > 185 || Math.Abs(y - label.Y) > 21) return false;
            found = true;

            // Neighbouring peaks belong to the same glyph. A second glyph is ambiguous
            // even if the second button's caption was missed by OCR.
            Cv2.Rectangle(scores, new Rect(hit.X - icon.Width / 2, hit.Y - icon.Height / 2,
                icon.Width, icon.Height), Scalar.Black, -1);
            Cv2.MinMaxLoc(scores, out _, out double second);
            if (!double.IsFinite(second) || second >= 0.86) return false;
        }
        return found;
    }

    internal static bool RequiresManualRelogin(IGameFrame game, Mat frame)
    {
        string text = CompactText(game.ReadText(frame, new Rect(500, 155, 920, 740)));
        return text.Contains("验证码") || text.Contains("安全验证") || text.Contains("完成验证") ||
            text.Contains("短信验证") || text.Contains("输入密码") || text.Contains("密码登录") || text.Contains("扫码");
    }

    private static string CompactText(IEnumerable<OcrWord> words) =>
        string.Concat(words.Select(word => word.Text)).Replace(" ", "").Replace("　", "");

    internal Point? ReviveButton { get; private set; }

    internal GameScreen Detect(IGameFrame game, Mat frame, DoorPrompt? door = null, bool? knownHud = null)
    {
        ReviveButton = null;
        bool? hud = knownHud;
        bool World() => hud ??= _hud.Visible(frame);
        var screen = ScreenRules.Detect(
            (name, area, threshold) => name == "MainUI" ? World() : Has(frame, name, Convert(area), threshold),
            () => _map.Slider(frame) != null, () => door?.Observe(game, frame) is not null,
            area => string.Concat(game.ReadText(frame, Convert(area)).Select(word => word.Text)).Replace(" ", ""),
            () => !World() && (ReviveButton = Revival.Find(game, frame)) != null);

        // F2 replaces the enterUID placeholder with the player's digits. Keep dialog,
        // login and loading classifications ahead of this fallback.
        if (screen == GameScreen.Unknown && IsSearchPanel(game, frame)) return GameScreen.Coop;
        return screen;

        static Rect Convert(ScreenRules.Area area) => new(area.X, area.Y, area.Width, area.Height);
    }

    private static readonly Rect SearchField = new(90, 70, 1320, 102);
    private static readonly Rect SearchButton = new(1450, 75, 350, 114);

    internal bool MatchesQuery(IGameFrame game, Mat frame, string expected) =>
        Has(frame, "search", SearchButton) && Detect(game, frame) == GameScreen.Coop &&
        CompactText(game.ReadText(frame, SearchField)) == expected;

    internal bool IsSearchPanel(IGameFrame game, Mat frame)
    {
        if (!Has(frame, "search", SearchButton)) return false;
        var permission = new Rect(130, 989, 520, 60);
        if (Has(frame, "enterUID", SearchField) || Has(frame, "确认后可加入", permission) ||
            Has(frame, "直接加入", permission) || Has(frame, "不允许加入", permission)) return true;
        var text = CompactText(game.ReadText(frame, SearchField));
        return text.Length is 9 or 10 && text.All(char.IsAsciiDigit);
    }

    // Called only at a transition, never inside the movement loop.
    internal async Task<bool> ConfirmWorldAsync(IGameWindow game, CancellationToken ct)
    {
        await Task.Delay(180, ct);
        using var next = GameVision.CaptureIfAvailable(game);
        return next is not null && Detect(game, next) == GameScreen.World;
    }

    internal async Task WaitForWorldAsync(IGameWindow game, Action<string>? report,
        Func<GameScreen, Mat, string>? consult, CancellationToken ct, TimeSpan? limit = null)
    {
        var recovery = new ScreenRecovery(consult);
        var updates = new ResourceUpdateWait();
        GameScreen? previous = null;
        GameScreen? reported = null;
        long started = Environment.TickCount64;
        long? hudMissingSince = null;
        double budget = limit?.TotalMilliseconds ?? 90_000;
        while (Environment.TickCount64 - started < budget)
        {
            ct.ThrowIfCancellationRequested();
            using var frame = GameVision.CaptureIfAvailable(game);
            long now = Environment.TickCount64;
            if (frame is null)
            {
                previous = null;
                recovery.InterruptObservation();
                hudMissingSince ??= now;
                if (updates.Active)
                {
                    updates.Hold(GameScreen.Unknown, now);
                    started = now;
                }
                await Task.Delay(updates.Active ? 1400 : 400, ct).ConfigureAwait(false);
                continue;
            }

            bool hud = _hud.Visible(frame);
            hudMissingSince = hud ? null : hudMissingSince ?? now;
            if (!updates.Active && hudMissingSince is long missing && now - missing < 700)
            {
                // Transitions can briefly hide the HUD. Wait using only small template checks.
                previous = null;
                recovery.InterruptObservation();
                await Task.Delay(250, ct).ConfigureAwait(false);
                continue;
            }

            var screen = Detect(game, frame, knownHud: hud);
            if (limit == null && screen is GameScreen.Loading or GameScreen.Unknown)
                budget = 150_000;
            if (updates.Hold(screen, now))
            {
                Status(GameScreen.Updating);
                previous = null;
                recovery.InterruptObservation();
                started = now;
                await Task.Delay(1400, ct).ConfigureAwait(false);
                continue;
            }
            if (screen == GameScreen.World)
            {
                if (previous == GameScreen.World) return;
                previous = screen;
                recovery.InterruptObservation();
                await Task.Delay(180, ct).ConfigureAwait(false);
                continue;
            }
            previous = screen;
            Status(screen);
            if (screen == GameScreen.Fallen && ReviveButton is { } button &&
                await Revival.TryAsync(game, button, report, ct).ConfigureAwait(false)) return;

            bool closed = recovery.ReturnIfStable(game, screen, ct, frame);
            int interval = closed ? 850 : screen is GameScreen.Unknown or GameScreen.Loading ? 750 : 450;
            await Task.Delay(interval, ct).ConfigureAwait(false);
        }
        throw new NavigationFailure("未能确认返回原神主界面") { WorldTimeout = true };

        void Status(GameScreen screen)
        {
            if (reported == screen) return;
            reported = screen;
            report?.Invoke(ScreenInfo.Describe(screen));
        }
    }

    public void Dispose()
    {
        _hud.Dispose();
        _map.Dispose();
        foreach (var image in _images.Values) image.Dispose();
        _images.Clear();
    }
}
