using System.Diagnostics;
using System.IO;
using System.Windows;
using SoulLink.Services;
using SoulLink.CoopSeat;

namespace SoulLink.Plugins.BgiAnomaly;

public sealed class BgiAnomalyPlugin : ISoulLinkDesktopPlugin, IDesktopModuleUpdateGuard, IServiceProvider
{
    internal const int MaxRules = 16;
    internal const int MaxActions = 16;
    private readonly Lock _gate = new();
    private readonly AnomalyStore _store = new(Path.Combine(AppIdentity.DataDir, "bgi-anomaly"));
    private readonly Dictionary<string, long> _triggered = new(StringComparer.Ordinal);
    private AnomalyConfig _config = new();
    private CancellationTokenSource? _lifetime;
    private IServiceProvider? _engine;
    private IDisposable? _link;
    public object? GetService(Type type) => type == typeof(Func<byte[], CancellationToken, Task<string>>)
        ? (Func<byte[], CancellationToken, Task<string>>)AnalyzeAsync : null;
    private FileStream? _lease;
    private Task _work = Task.CompletedTask;
    private bool _stopping;
    private bool _suspended;
    private string? _startError;
    private string _status = "";

    internal sealed record Trial(AnomalyMatch? Match, int Width, int Height);

    public string Id => "bgi-anomaly";
    internal AnomalyConfig Config => Volatile.Read(ref _config);
    internal string? StartError => _startError;
    internal string Status => Volatile.Read(ref _status);
    internal event Action? StatusChanged;

    public void Start()
    {
        lock (_gate)
        {
            if (_lifetime != null) return;
            _stopping = false;
            _suspended = false;
            _startError = null;
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(ModuleMessaging.AccountLifetime);
            try
            {
                _lease = _store.Acquire();
                var config = _store.Read();
                Validate(config);
                Volatile.Write(ref _config, config);
                _status = "按需识别，空闲时不检查会话。";
                DesktopPlugins.Changed += BindEngine;
                BindEngine();
            }
            catch (Exception ex)
            {
                DesktopPlugins.Changed -= BindEngine;
                _lease?.Dispose();
                _lease = null;
                _startError = "无法加载异常识别规则，或另一 SoulLink 实例正在使用这份配置。";
                ApplicationLog.Write(Id, "启动失败 · " + ex.GetType().Name);
            }
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? lifetime;
        Task pending;
        lock (_gate)
        {
            lifetime = _lifetime;
            if (lifetime == null) return;
            _stopping = true;
            DesktopPlugins.Changed -= BindEngine;
            _link?.Dispose();
            _link = null;
            _engine = null;
            pending = _work;
        }
        await lifetime.CancelAsync().ConfigureAwait(false);
        try { await pending.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ApplicationLog.Write(Id, "结束检查 · " + ex.GetType().Name); }
        finally
        {
            lock (_gate)
            {
                _lifetime = null;
                _lease?.Dispose();
                _lease = null;
                _triggered.Clear();
                StatusChanged = null;
                lifetime.Dispose();
            }
        }
    }

    public FrameworkElement CreateLobbyView() => new BgiAnomalyView(this);

    public bool TrySuspendForUpdate()
    {
        lock (_gate)
        {
            if (!_work.IsCompleted) return false;
            _suspended = true;
            return true;
        }
    }

    public void ResumeAfterFailedUpdate()
    {
        lock (_gate) _suspended = false;
    }

    public void SetLobbyViewActive(FrameworkElement view, bool active)
    {
        if (view is BgiAnomalyView settings) settings.SetActive(active);
    }

    internal byte[] ReadTemplate(string name) => _store.ReadTemplate(name);

    internal void Save(AnomalyConfig config, byte[]? imported = null, string? ruleId = null)
    {
        lock (_gate)
        {
            if (_stopping || _suspended || _lease == null) throw new InvalidOperationException("模块当前无法保存设置。");
            if (imported != null)
            {
                _ = Prepare(imported);
                if (!config.Rules.Any(rule => rule.Id == ruleId)) throw new InvalidDataException("模板对应的规则不存在。");
                config = config with
                {
                    Rules = config.Rules.Select(rule => rule.Id == ruleId ? rule with { TemplateFile = rule.Id } : rule).ToArray()
                };
            }
            config = config with { Enabled = false };
            Validate(config);
            if (imported != null)
            {
                string name = _store.WriteTemplate(imported);
                config = config with
                {
                    Rules = config.Rules.Select(rule => rule.Id == ruleId ? rule with { TemplateFile = name } : rule).ToArray()
                };
            }
            _store.Write(config);
            Volatile.Write(ref _config, config);
            try { _store.DeleteUnusedTemplates(config); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        ApplicationLog.Write(Id, $"operation=save result=ok rules={config.Rules.Count}");
        Report("设置已保存，等待调用。");
    }

    internal Task<Trial> TestAsync(AnomalyRule rule, byte[]? imported)
    {
        ValidateRule(rule, requireTemplate: imported == null);
        return RunOnce(async token =>
        {
            var template = Prepare(imported ?? _store.ReadTemplate(rule.TemplateFile), token);
            var session = ModuleMessaging.OpenAnomalySession(rule.AccountId, rule.TargetBinding);
            var frame = await session.CaptureAsync(() => true, token).ConfigureAwait(false);
            var image = FramePixels(frame);
            return MatchForTrial(image, template, rule.Threshold, token);
        });
    }

    internal Task<Trial> TestImageAsync(byte[] template, byte[] image, double threshold) => RunOnce(token =>
        Task.FromResult(MatchForTrial(AnomalyStore.Pixels(AnomalyStore.Decode(image)), Prepare(template, token), threshold, token)));

    private static Trial MatchForTrial(AnomalyImage image, AnomalyTemplate template, double threshold, CancellationToken token) =>
        new(AnomalyTemplateMatcher.Find(image, template, threshold, token), image.Width, image.Height);

    internal Task<string> AnalyzeAsync(byte[] image, CancellationToken ct = default) =>
        RunOnce(token => Task.FromResult(ScreenInfo.Advice(ScreenAnalysis.Analyze(image, token))), ct);

    private Task<T> RunOnce<T>(Func<CancellationToken, Task<T>> run, CancellationToken ct = default,
        [System.Runtime.CompilerServices.CallerMemberName] string operation = "")
    {
        lock (_gate)
        {
            if (_stopping || _suspended || _lease == null || _lifetime is not { IsCancellationRequested: false } lifetime)
                throw new InvalidOperationException("模块尚未就绪。");
            if (!_work.IsCompleted) throw new InvalidOperationException("正在处理上一项请求。");
            var task = Task.Run(async () =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, ct);
                linked.Token.ThrowIfCancellationRequested();
                try
                {
                    var result = await run(linked.Token).ConfigureAwait(false);
                    if (result is Trial trial)
                        ApplicationLog.Write(Id, $"operation={operation} result=ok matched={trial.Match != null}");
                    return result;
                }
                catch (Exception error) when (!linked.IsCancellationRequested)
                {
                    ApplicationLog.Write(Id, $"operation={operation} result=failed reason={error.GetType().Name}");
                    throw;
                }
            });
            _work = task;
            return task;
        }
    }

    // Only the saved rule explicitly selected by the user can send input.
    internal Task<string> HandleOnceAsync(string id) => RunOnce(async token =>
    {
        var config = Config;
        var rule = config.Rules.SingleOrDefault(r => r.Id == id && r.Enabled)
            ?? throw new InvalidOperationException("请先保存并启用这条规则。");
        bool Armed() => !token.IsCancellationRequested && ReferenceEquals(Config, config);
        var session = ModuleMessaging.OpenAnomalySession(rule.AccountId, rule.TargetBinding);
        var template = Prepare(_store.ReadTemplate(rule.TemplateFile), token);
        var first = await session.CaptureAsync(Armed, token).ConfigureAwait(false);
        if (AnomalyTemplateMatcher.Find(FramePixels(first), template, rule.Threshold, token) is not { } previous)
            return "当前画面未命中该规则，未执行动作。";
        if (rule.Actions.Count == 0) return $"已识别「{rule.Name}」，未配置动作。";
        if (_triggered.TryGetValue(id, out long at) && Stopwatch.GetElapsedTime(at).TotalSeconds < rule.CooldownSeconds)
            return "规则尚在冷却期，未执行动作。";
        await Task.Delay(350, token).ConfigureAwait(false);
        var second = await session.CaptureAsync(Armed, token).ConfigureAwait(false);
        long capturedAt = Stopwatch.GetTimestamp();
        if (first.Width != second.Width || first.Height != second.Height ||
            AnomalyTemplateMatcher.Find(FramePixels(second), template, rule.Threshold, token) is not { } match ||
            Math.Abs(match.CenterX - previous.CenterX) > 8 || Math.Abs(match.CenterY - previous.CenterY) > 8 ||
            Stopwatch.GetElapsedTime(capturedAt).TotalSeconds > 3 || !Armed())
            return "连续两帧未稳定命中，未执行动作。";
        _triggered[id] = Stopwatch.GetTimestamp();
        await ExecuteAsync(session, rule, match, second, Armed, token).ConfigureAwait(false);
        await Task.Delay(450, token).ConfigureAwait(false);
        var after = await session.CaptureAsync(Armed, token).ConfigureAwait(false);
        bool cleared = AnomalyTemplateMatcher.Find(FramePixels(after), template, rule.Threshold, token) == null;
        ApplicationLog.Write(Id, $"operation=handle-once result=completed cleared={cleared}", rule.AccountId);
        return cleared ? "已执行一次，复核时异常模板已消失。" : "异常模板仍可见，已停止，请手动检查。";
    });

    // The engine publishes a registration point, not a polling loop. Only a persistent unknown screen may supply one in-memory frame.
    private void BindEngine()
    {
        lock (_gate)
        {
            if (_stopping || _lease == null) return;
            var engine = DesktopPlugins.GetActive("game-automation") as IServiceProvider;
            if (ReferenceEquals(engine, _engine)) return;
            _link?.Dispose();
            _link = null;
            _engine = engine;
            if (engine?.GetService(typeof(Func<string, Func<string, byte[]?, CancellationToken, Task<string>>, IDisposable>)) is
                Func<string, Func<string, byte[]?, CancellationToken, Task<string>>, IDisposable> register)
                _link = register("screen-advice-v1", Advise);
        }
    }

    private Task<string> Advise(string code, byte[]? bgr, CancellationToken ct)
    {
        if (!Enum.TryParse<GameScreen>(code, out var screen) || !Enum.IsDefined(screen) || screen.ToString() != code)
            return Task.FromResult("manual");
        if (screen == GameScreen.Unknown && bgr is { Length: 1920 * 1080 * 3 })
            return RunOnce(token =>
            {
                var image = System.Windows.Media.Imaging.BitmapSource.Create(1920, 1080, 96, 96,
                    System.Windows.Media.PixelFormats.Bgr24, null, bgr, 1920 * 3);
                var found = ScreenAnalysis.Analyze(image, token);
                Report("轻量执行器 · " + ScreenInfo.Advice(found));
                // Never grant new input based on an ambiguous frame.
                return Task.FromResult(found == GameScreen.Unknown ? "wait" : "manual");
            }, ct);
        lock (_gate)
        {
            if (_stopping || _suspended || _lease == null) return Task.FromResult("offline");
            Report("轻量执行器 · " + ScreenInfo.Advice(screen));
            return Task.FromResult(ScreenInfo.Plan(screen));
        }
    }

    private static async Task ExecuteAsync(ModuleMessaging.AnomalySession session, AnomalyRule rule, AnomalyMatch match,
        SessionStillCapture.Frame frame, Func<bool> armed, CancellationToken token)
    {
        foreach (var action in rule.Actions)
        {
            if (!armed()) throw new OperationCanceledException();
            if (action.Kind == AnomalyActionKind.Delay)
            {
                await Task.Delay(action.DelayMs, token).ConfigureAwait(false);
                continue;
            }
            bool keyboard = action.Kind == AnomalyActionKind.KeyPress;
            string button = action.Kind switch
            {
                AnomalyActionKind.KeyPress => action.Key,
                AnomalyActionKind.RightClick => "right",
                AnomalyActionKind.MiddleClick => "middle",
                _ => "left"
            };
            await session.SendAsync(keyboard ? "key" : "click", button, match.CenterX + action.OffsetX,
                match.CenterY + action.OffsetY, action.Kind == AnomalyActionKind.DoubleClick ? 2 : 1,
                frame.Width, frame.Height, armed, token).ConfigureAwait(false);
        }
    }

    internal static AnomalyTemplate Prepare(byte[] bytes, CancellationToken token = default) =>
        AnomalyTemplateMatcher.Prepare(AnomalyStore.Pixels(AnomalyStore.Decode(bytes)), token)
        ?? throw new InvalidDataException("模板有效像素太少，请换一张清晰的异常截图。");

    private static AnomalyImage FramePixels(SessionStillCapture.Frame frame)
    {
        var pixels = AnomalyStore.Pixels(AnomalyStore.Decode(frame.Jpeg));
        if (pixels.Width != frame.Width || pixels.Height != frame.Height)
            throw new InvalidDataException("截图尺寸与会话返回的数据不一致。");
        return pixels;
    }

    private static void Validate(AnomalyConfig config)
    {
        if (config.IntervalSeconds is < 3 or > 120 || config.Rules == null || config.Rules.Count > MaxRules)
            throw new InvalidDataException("检查间隔应为 3 到 120 秒，最多 16 条规则。");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in config.Rules)
        {
            ValidateRule(rule, requireTemplate: true);
            if (!ids.Add(rule.Id)) throw new InvalidDataException("规则 ID 重复。");
        }
    }

    private static void ValidateRule(AnomalyRule rule, bool requireTemplate)
    {
        if (rule == null || !Guid.TryParseExact(rule.Id, "N", out _) || string.IsNullOrWhiteSpace(rule.Name)
            || rule.Name.Length > 64 || string.IsNullOrWhiteSpace(rule.AccountId) || rule.TargetBinding?.Length != 64
            || rule.CooldownSeconds is < 5 or > 600 || !double.IsFinite(rule.Threshold) || rule.Threshold is < 0.5 or > 1
            || (requireTemplate && !AnomalyStore.IsTemplateName(rule.TemplateFile))
            || rule.Actions == null || rule.Actions.Count > MaxActions)
            throw new InvalidDataException("请核对规则名称、目标会话、模板、匹配阈值（50%～100%）和冷却时间（5～600 秒）。");
        foreach (var action in rule.Actions)
        {
            if (action == null || !Enum.IsDefined(action.Kind) || action.OffsetX is < -8192 or > 8192
                || action.OffsetY is < -8192 or > 8192 || action.DelayMs is < 0 or > 5000
                || (action.Kind == AnomalyActionKind.KeyPress &&
                    (string.IsNullOrWhiteSpace(action.Key) || action.Key.Length > 64 ||
                     action.Key.Split('+').Any(key => InputKeys.ParseVk(key) == 0))))
                throw new InvalidDataException("请检查鼠键动作。组合键示例为 Ctrl+A，单步等待最长 5000 毫秒。");
        }
    }

    private void Report(string value)
    {
        if (value == Volatile.Read(ref _status)) return;
        Volatile.Write(ref _status, value);
        StatusChanged?.Invoke();
    }
}
