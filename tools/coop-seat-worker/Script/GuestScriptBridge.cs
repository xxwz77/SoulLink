using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed class GuestScriptBridge(
    GuestScriptAssets assets, IGameWindow game, SeatNavigation navigation, PotParty party,
    Action<string> report, Action<string> diagnostic, CancellationToken ct, bool watch, bool module = false, byte[]? matchImage = null) : IDisposable
{
    internal const string ModuleApi = """
        ((hostSync, hostAsync, settingsJson) => {
          globalThis.api = Object.freeze({
            settings: Object.freeze(JSON.parse(settingsJson)),
            sync: (op, ...args) => JSON.parse(hostSync(op, JSON.stringify(args))),
            run: async (op, ...args) => JSON.parse(await hostAsync(op, JSON.stringify(args)))
          });
        })
        """;

    private readonly Dictionary<int, Frame> _frames = [];
    private readonly Dictionary<string, Mat> _templates = new(StringComparer.Ordinal);
    private int _nextFrame;
    private int _currentSeat;
    private int _routesCompleted;
    private (double X, double Y) _lastPoint;
    private bool _uidEntered;
    private string? _lastQuery;
    private bool _searchClicked;
    private bool _requestSent;
    private bool _hostConfirmed;
    private bool _routeActive;
    private bool _routeVerified;
    private bool _holding;
    private bool _soloConfirmed;
    private int _probe;
    private ExceptionDispatchInfo? _fatal;
    internal bool Left { get; private set; }
    internal string? FailureReason { get; private set; }

    private readonly GameHud _hud = new();
    private static readonly Rect SignArea = new(200, 10, 400, 70);
    private static readonly Rect FullArea = new(0, 0, 1920, 1080);

    internal string Sync(string command, string json)
    {
        ct.ThrowIfCancellationRequested();
        _fatal?.Throw();
        try
        {
            return SyncCore(command, json);
        }
        catch (Exception error)
        {
            _fatal = ExceptionDispatchInfo.Capture(error);
            throw;
        }
    }

    private string SyncCore(string command, string json)
    {
        using var document = JsonDocument.Parse(json);
        var args = document.RootElement;
        switch (command)
        {
            case "progress" when module:
                string code = args[0].GetString()!;
                if (!code.StartsWith("guest-", StringComparison.Ordinal) || ExecutionDiagnostics.Phase(code) == null)
                    throw new InvalidDataException();
                diagnostic(code);
                break;
            case "fail" when module:
                string reason = args[0].GetString()!;
                if (!reason.StartsWith("guest-", StringComparison.Ordinal) || ExecutionDiagnostics.Reason(reason) == null)
                    throw new InvalidDataException();
                FailureReason = reason;
                throw new InvalidOperationException("模块任务未完成。");
            case "signal" when module:
                var signal = args[0].GetString()!;
                if (!GuestDispatch.IsJoinObservation(signal) && signal is not ("positioned:2" or "positioned:3" or "positioned:4" or "left:2" or "left:3" or "left:4") &&
                    !(watch && Regex.IsMatch(signal, @"\Awatch:[234]:[1-9][0-9]?\z")))
                    throw new InvalidDataException();
                report(signal);
                Left = signal.StartsWith("left:", StringComparison.Ordinal);
                break;
            case "pause" when module:
                if (_routeActive || _frames.Count != 0) throw new InvalidOperationException();
                ClearImages();
                navigation.ReleaseMaps();
                game.SuspendCapture();
                break;
            case "panel" when module:
                using (var panel = GameVision.CaptureIfAvailable(game))
                    return Encode(panel != null && party.IsGuestPanel(panel));
            case "path": return Encode(assets.List(args[0].GetString()!));
            case "folder": return Encode(assets.IsDirectory(args[0].GetString()!));
            case "image":
                var path = GuestScriptAssets.Normalize(args[0].GetString()!);
                _ = Template(path);
                return Encode(path);
            case "capture":
                if (_frames.Count >= 8) throw new InvalidOperationException("团购识图帧未妥善释放。");
                int id = ++_nextFrame;
                try { _frames.Add(id, Capture()); }
                catch (TimeoutException) when (module) { return "null"; }
                return Encode(id);
            case "dispose":
                if (_frames.Remove(args[0].GetInt32(), out var disposed)) disposed.Dispose();
                break;
            case "find":
                return Encode(FindForScript(args));
            case "matchImage" when module && matchImage != null:
                using (var region = new Mat(_frames[args[0].GetInt32()].Gray, Area(args[1])))
                    return Encode(TextTemplate.Score(region, matchImage, args[2].GetInt32(), args[3].GetInt32()));
            case "meanGray" when module:
                using (var region = new Mat(_frames[args[0].GetInt32()].Gray, Area(args[1])))
                    return Encode(region.Mean().Val0);
            case "ocr":
                return Encode(ReadLines(_frames[args[0].GetInt32()].Bgr, Area(args[1])));
            case "hit":
                ClickHit(_frames[args[0].GetInt32()], args[1].GetInt32());
                break;
            case "press":
                var key = args[0].GetString()!;
                if (key == "F2") _uidEntered = _searchClicked = false;
                if (key is "F2" or "1" or "2" or "3" or "4" || key == "F" && _routeActive)
                    game.Press(key);
                else throw new InvalidOperationException("团购脚本请求了超出动作范围的按键。");
                break;
            case "move":
                if (args[0].GetInt32() != 1555 || args[1].GetInt32() != 860)
                    throw new InvalidOperationException("团购脚本请求了超出范围的光标位置。");
                game.MoveTo(1555, 860);
                break;
            case "click":
                if (!_routeActive || args[0].GetInt32() != 960 || args[1].GetInt32() != 540)
                    throw new InvalidOperationException("团购脚本请求了超出范围的点击。");
                game.Click(960, 540);
                break;
            case "hasQuery":
                if (_hostConfirmed || args[0].GetString() is not { } expected || (!module && _lastQuery != expected))
                    return "false";
                using (var query = GameVision.CaptureIfAvailable(game))
                using (var screens = new GameScreens())
                {
                    _uidEntered = query != null && screens.MatchesQuery(game, query, expected);
                    if (_uidEntered) _lastQuery = expected;
                    return Encode(_uidEntered);
                }
            case "text":
                string uid = args[0].GetString()!;
                if (_hostConfirmed || uid.Length is < 9 or > 10 || !uid.All(char.IsAsciiDigit))
                    throw new InvalidOperationException("团购脚本请求了无效的 UID 输入。");
                game.InputText(uid);
                _lastQuery = uid;
                _uidEntered = true;
                break;
            default: throw new InvalidOperationException("团购脚本请求了未支持的操作。");
        }
        return "null";
    }

    internal async Task<string> Async(string command, string json)
    {
        ct.ThrowIfCancellationRequested();
        _fatal?.Throw();
        using var document = JsonDocument.Parse(json);
        var args = document.RootElement;
        switch (command)
        {
            case "wait":
                await Task.Delay((int)Math.Clamp(args[0].GetDouble(), 0, module ? 60_000 : 15_000), ct).ConfigureAwait(false);
                break;
            case "tryMain" when module:
                try
                {
                    var timeout = TimeSpan.FromMilliseconds(Math.Clamp(args[0].GetInt32(), 1000, 30000));
                    await game.ReturnMainAsync(ct, timeout).ConfigureAwait(false);
                    return "true";
                }
                catch (NavigationFailure ex) when (ex.WorldTimeout) { return "false"; }
            case "main":
                await game.ReturnMainAsync(ct).ConfigureAwait(false);
                break;
            case "statue":
                await navigation.TeleportStatueAsync().ConfigureAwait(false);
                break;
            case "position":
                var (x, y) = await navigation.PositionAsync().ConfigureAwait(false);
                return Encode(new { x, y });
            case "route" when !module:
                await RunRouteAsync(args[0].GetString()!).ConfigureAwait(false);
                break;
            case "wheel":
                if (_routeActive) game.Wheel(GuestScriptAssets.WheelDelta(args[0].GetString()!));
                await Task.Delay(5, ct).ConfigureAwait(false);
                break;
            case "observe" when module:
                try { return Encode((await party.ObserveGuestHoldAsync(ct).ConfigureAwait(false)).ToString()); }
                finally { game.SuspendCapture(); }
            case "runFile" when module:
                return await RunSnapshotAsync(args[0].GetString()!, args[1].GetInt32()).ConfigureAwait(false);
            case "guest" when !module:
                int position = args[0].GetInt32();
                if (!_requestSent || position is < 2 or > 4 || !await ConfirmSignAsync(position).ConfigureAwait(false))
                    throw new InvalidOperationException("无法核实当前游戏内队伍编号。");
                _currentSeat = position;
                break;
            case "host" when !module:
                if (_currentSeat is < 2 or > 4)
                    throw new InvalidOperationException("尚未核实当前游戏内队伍编号。");
                _hostConfirmed = true;
                diagnostic("guest-joined");
                break;
            case "verifyRoute" when !module:
                await VerifyRouteAsync().ConfigureAwait(false);
                break;
            case "holding" when !module:
                if (!_routeVerified || _holding) throw new InvalidOperationException("团购占位路线未完成。");
                // No pathing or pickup is in flight. Drop the script's image cache
                // before the low-frequency checks for returning to solo.
                ClearImages();
                game.SuspendCapture();
                _holding = true;
                report($"positioned:{_currentSeat}");
                break;
            case "minute" when !module:
                if (!_holding || Left) throw new InvalidOperationException();
                await Task.Delay(TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
                try
                {
                    var state = await party.ObserveGuestHoldAsync(ct).ConfigureAwait(false);
                    _soloConfirmed = state == PotParty.GuestHoldStatus.Solo;
                    if (watch && state == PotParty.GuestHoldStatus.Holding)
                        report($"watch:{_currentSeat}:{++_probe}");
                    return Encode(_soloConfirmed);
                }
                finally { game.SuspendCapture(); }
            case "left" when !module:
                if (!_holding || !_soloConfirmed)
                    throw new InvalidOperationException("无法核实已回到单人世界。");
                if (Left) break;
                Left = true;
                report($"left:{_currentSeat}");
                break;
            default: throw new InvalidOperationException("团购脚本请求了未支持的异步操作。");
        }
        return "null";
    }

    private async Task<string> RunSnapshotAsync(string name, int index)
    {
        if (!_requestSent || _routeActive || index is < 2 or > 4 || name != Path.GetFileName(name) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || ExecutionData.Route(name) is null)
            throw new InvalidDataException("路线不在本次模块快照中。");
        var path = Path.Combine(AppContext.BaseDirectory, name);
        var nodes = SeatRoute.Read(path, "");
        var end = nodes[^1].Point;
        _routeActive = true;
        try
        {
            diagnostic($"guest-leg-start-{index}-1");
            await navigation.RunFileAsync(nodes).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            diagnostic($"guest-leg-end-{index}-1");
            return Encode(new { x = end.X, y = end.Y });
        }
        finally { _routeActive = false; }
    }

    private async Task RunRouteAsync(string path)
    {
        if (!_hostConfirmed || _routeVerified || _routeActive)
            throw new InvalidOperationException("当前状态不允许执行团购占位路线。");
        int count = assets.RouteCount(_currentSeat);
        // The original script can repeat the whole route once after arriving back near the statue.
        if (_routesCompleted >= 2 * count) throw new InvalidOperationException("团购占位路线重试超过上限。");
        int leg = _routesCompleted % count;
        using var stream = assets.OpenRoute(path, _currentSeat, leg, out double x, out double y);
        string diagnosticId = FormattableString.Invariant($"{_currentSeat}-{leg + 1}");
        _routeActive = true;
        try
        {
            diagnostic("guest-leg-start-" + diagnosticId);
            await navigation.RunAsync(stream.Name).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            diagnostic("guest-leg-end-" + diagnosticId);
            _routesCompleted++;
            _lastPoint = (x, y);
        }
        finally
        {
            _routeActive = false;
        }
    }

    private async Task VerifyRouteAsync()
    {
        if (!_hostConfirmed || _routesCompleted == 0 || _routesCompleted % assets.RouteCount(_currentSeat) != 0)
            throw new InvalidOperationException("团购占位路线未完整执行。");
        var (x, y) = await navigation.PositionAsync().ConfigureAwait(false);
        if (!double.IsFinite(x) || !double.IsFinite(y) ||
            double.Hypot(x - _lastPoint.X, y - _lastPoint.Y) > 25 ||
            !await ConfirmSignAsync(_currentSeat).ConfigureAwait(false))
            throw new InvalidOperationException("无法核实团购占位路线的终点及队伍编号。");
        _routeVerified = true;
        navigation.ReleaseMaps();
    }

    private async Task<bool> ConfirmSignAsync(int expected)
    {
        long started = Environment.TickCount64;
        int stable = 0;
        while (Environment.TickCount64 - started < 12_000)
        {
            ct.ThrowIfCancellationRequested();
            try { stable = HasSign(expected) ? stable + 1 : 0; }
            catch (TimeoutException) { stable = 0; }
            if (stable == 2) return true;
            await Task.Delay(350, ct).ConfigureAwait(false);
        }
        return false;
    }

    private bool HasSign(int expected)
    {
        using var frame = Capture();
        return _hud.Visible(frame.Bgr) && HasSign(frame, expected);
    }

    private bool HasSign(Frame frame, int expected)
    {
        for (int i = 0; i <= 4; i++)
        {
            bool exists = Find(frame, GuestScriptAssets.Recognition + $"{i}P.png", SignArea, 0.95) is not null;
            if (exists != (i == expected)) return false;
        }
        return true;
    }

    private Frame Capture()
    {
        var mat = game.Capture();
        if (mat.Cols == 1920 && mat.Rows == 1080 && mat.Type() == MatType.CV_8UC3) return new Frame(mat);
        mat.Dispose();
        throw new InvalidOperationException("团购脚本需要 1920×1080 的游戏客户区图像。");
    }

    private int[]? FindForScript(JsonElement args)
    {
        var frame = _frames[args[0].GetInt32()];
        string path = args[1].GetString()!;
        // The navigator owns the two-frame revival check; never race it with JS input.
        if (path == GuestScriptAssets.Recognition + "复苏.png") return null;
        Rect? match = Find(frame, path, Area(args[2]), args[3].GetDouble());
        if (match is not { } hit) return null;
        if (module && path == GuestScriptAssets.Recognition + "requestEnter.png" && args[2].ValueKind == JsonValueKind.Null)
        {
            using var screens = new GameScreens();
            if (_lastQuery == null || !screens.MatchesQuery(game, frame.Bgr, _lastQuery)) return null;
        }
        int index = frame.Hits.Count;
        frame.Hits.Add((path, hit));
        return [hit.X, hit.Y, hit.Width, hit.Height, index];
    }

    private Rect? Find(Frame frame, string path, Rect area, double threshold)
    {
        if (area.Width <= 0 || area.Height <= 0) return null;
        var template = Template(path);
        if (template.Cols > area.Width || template.Rows > area.Height) return null;
        using var view = new Mat(frame.Gray, area);
        using var scores = new Mat();
        Cv2.MatchTemplate(view, template, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double best, out _, out Point location);
        if (best < threshold) return null;
        return new Rect(area.X + location.X, area.Y + location.Y, template.Cols, template.Rows);
    }

    private Mat Template(string path)
    {
        if (_templates.TryGetValue(path, out var existing)) return existing;
        if (_templates.Count >= 512) throw new InvalidDataException("团购识图资源数量过多。");
        var template = Cv2.ImDecode(assets.ReadImage(path), ImreadModes.Grayscale);
        if (template.Empty() || template.Cols > 1920 || template.Rows > 1080)
        {
            template.Dispose();
            throw new InvalidDataException("团购识图资源无效。");
        }
        _templates.Add(path, template);
        return template;
    }

    private void ClickHit(Frame frame, int index)
    {
        var (path, hit) = frame.Hits[index];
        int x = hit.X + hit.Width / 2;
        int y = hit.Y + hit.Height / 2;
        switch (path)
        {
            case GuestScriptAssets.Recognition + "enterUID.png" when !_hostConfirmed:
                _uidEntered = false;
                _searchClicked = false;
                break;
            case GuestScriptAssets.Recognition + "search.png" when !_hostConfirmed && _uidEntered:
                _searchClicked = true;
                diagnostic("guest-search");
                break;
            case GuestScriptAssets.Recognition + "requestEnter.png" when !_hostConfirmed && _searchClicked && y < 300:
                _searchClicked = false;
                break;
            case GuestScriptAssets.LeaveTeam when _holding:
                break;
            default: throw new InvalidOperationException("团购脚本请求了超出当前状态的界面点击。");
        }
        ct.ThrowIfCancellationRequested();
        game.Click(x, y);
        if (path == GuestScriptAssets.Recognition + "requestEnter.png")
        {
            diagnostic(_requestSent ? "guest-apply-again" : "guest-apply");
            _requestSent = true;
        }
    }

    private string[] ReadLines(Mat frame, Rect area)
    {
        var words = game.ReadText(frame, area)
            .Where(item => !string.IsNullOrWhiteSpace(item.Text)).OrderBy(item => item.Y).ToList();
        var lines = new HashSet<string>(StringComparer.Ordinal);
        while (words.Count > 0)
        {
            int y = words[0].Y;
            int count = words.TakeWhile(word => word.Y <= y + 10).Count();
            var row = words.Take(count).OrderBy(word => word.X).Select(word => word.Text.Trim()).ToArray();
            words.RemoveRange(0, count);
            var line = string.Join(' ', row);
            lines.Add(line);
            var compact = string.Concat(row);
            lines.Add(compact);
            foreach (Match uid in Regex.Matches(compact, @"UID[:：]?(\d{8,10})(?!\d)", RegexOptions.IgnoreCase))
                lines.Add(uid.Groups[1].Value);
        }
        return lines.ToArray();
    }

    private static Rect Area(JsonElement values) => values.ValueKind == JsonValueKind.Null ? FullArea :
        new Rect(values[0].GetInt32(), values[1].GetInt32(), values[2].GetInt32(), values[3].GetInt32()) & FullArea;

    private static string Encode<T>(T value) => JsonSerializer.Serialize(value);

    public void Dispose()
    {
        _hud.Dispose();
        ClearImages();
    }

    private void ClearImages()
    {
        foreach (var frame in _frames.Values) frame.Dispose();
        foreach (var template in _templates.Values) template.Dispose();
        _frames.Clear();
        _templates.Clear();
    }

    private sealed class Frame(Mat bgr) : IDisposable
    {
        private Mat? _gray;
        internal Mat Bgr { get; } = bgr;
        internal List<(string Path, Rect Match)> Hits { get; } = [];
        internal Mat Gray
        {
            get
            {
                if (_gray is not null) return _gray;
                _gray = new Mat();
                Cv2.CvtColor(Bgr, _gray, ColorConversionCodes.BGR2GRAY);
                return _gray;
            }
        }
        public void Dispose()
        {
            _gray?.Dispose();
            Bgr.Dispose();
        }
    }

    internal const string Prelude = """
        ((hostSync, hostAsync, settingsJson) => {
          const sync = (operation, ...args) => JSON.parse(hostSync(operation, JSON.stringify(args)));
          const run = async (operation, ...args) => JSON.parse(await hostAsync(operation, JSON.stringify(args)));
          const blank = () => {};
          const noop = Object.freeze({info: blank, warn: blank, error: blank, debug: blank, send: blank});
          function capture() {
            const id = sync("capture");
            let disposed = false;
            function find(ro) {
              const found = sync("find", id, ro.path, ro.area, ro.Threshold);
              if (!found) return { isExist: () => false, isEmpty: () => true };
              const [x, y, width, height, hit] = found;
              return { x, y, width, height, isExist: () => true, isEmpty: () => false,
                click: () => sync("hit", id, hit) };
            }
            return { find, Find: find,
              findMulti: ro => sync("ocr", id, ro.area).map(text => ({text})),
              dispose: () => { if (!disposed) { sync("dispose", id); disposed = true; } }
            };
          }
          async function confirmHostCards() {
            for (let i = 0; i < 2; i++) {
              const frame = capture();
              try {
                if (!frame.find(leaveTeamRo).isExist() ||
                  identifyPlayerCard(readCardLines(frame, 0), currentRoster())?.position !== 1)
                  throw new Error("无法核实多人界面中的指定房主");
              } finally {
                frame.dispose();
              }
              if (!i) await run("wait", 500);
            }
          }
          Object.assign(globalThis, {
            settings: JSON.parse(settingsJson),
            file: { ReadImageMatSync: path => sync("image", path), ReadPathSync: path => sync("path", path),
              IsFolder: path => sync("folder", path) },
            RecognitionObject: {
              TemplateMatch: (path, ...r) => ({ path, area: r.length ? r : null, Threshold: 0.8, InitTemplate: blank }),
              ocr: (...r) => ({ area: r })
            },
            captureGameRegion: capture,
            sleep: ms => run("wait", ms),
            setGameMetrics: (w, h, dpi) => { if (w !== 1920 || h !== 1080 || dpi !== 1) throw new Error("不支持的坐标系"); },
            dispatcher: { AddTrigger: blank },
            RealtimeTimer: function(name) { if (name !== "AutoSkip") throw new Error("未支持的触发器"); },
            genshin: { returnMainUi: () => run("main"), getPositionFromMap: () => run("position"),
              tpToStatueOfTheSeven: () => run("statue"), clearPartyCache: blank },
            pathingScript: { runFile: path => run("route", path) },
            keyMouseScript: { runFile: path => run("wheel", path) },
            keyPress: key => sync("press", key),
            moveMouseTo: (x, y) => sync("move", x, y),
            inputText: value => sync("text", value),
            click: (x, y) => sync("click", x, y),
            log: noop,
            notification: noop,
            __seat: {
              hasQuery: uid => sync("hasQuery", uid),
              requireGuest: async position => {
                await run("guest", position);
                sync("press", "F2");
                await run("wait", 1200);
                try { await confirmHostCards(); } finally { await run("main"); }
                await run("host");
              },
              verifyRoute: () => run("verifyRoute"),
              confirmHolding: async () => { await confirmHostCards(); await run("holding"); },
              checkMinute: () => run("minute"),
              confirmLeft: () => run("left")
            }
          });
        })
        """;
}
