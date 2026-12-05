using System.Diagnostics;
using System.IO;
using System.Windows;
using SoulLink.Services;

namespace SoulLink.Plugins.BgiAnomaly;

public sealed class BgiAnomalyPlugin : ISoulLinkDesktopPlugin
{
    internal const int MaxRules = 16;
    internal const int MaxActions = 16;
    private readonly Lock _gate = new();
    private readonly AnomalyStore _store = new(Path.Combine(AppIdentity.DataDir, "bgi-anomaly"));
    private readonly Dictionary<string, Detection> _detections = new(StringComparer.Ordinal);
    private AnomalyConfig _config = new();
    private CancellationTokenSource? _lifetime;
    private IDisposable? _tick;
    private FileStream? _lease;
    private Task _work = Task.CompletedTask;
    private Task<Trial>? _trial;
    private long _nextScan;
    private bool _stopping;
    private bool _suspended;
    private string? _startError;
    private string _status = "";

    private sealed class Detection
    {
        internal (int Session, long Logon) Identity;
        internal AnomalyTemplate? Template;
        internal AnomalyMatch? Previous;
        internal long PreviousAt;
        internal bool Latched;
        internal long Triggered;
    }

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
            _nextScan = 0;
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(ModuleMessaging.AccountLifetime);
            try
            {
                _lease = _store.Acquire();
                var config = _store.Read();
                Validate(config);
                Volatile.Write(ref _config, config);
                _status = config.Enabled ? "等待检查所选会话。" : "自动识别已关闭。";
                _tick = TickHub.RegisterBackground(Id, 1, Tick);
            }
            catch (Exception ex)
            {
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
            _tick?.Dispose();
            _tick = null;
            pending = Task.WhenAll(_work, _trial ?? Task.CompletedTask);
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
                _detections.Clear();
                _trial = null;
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
            if (!_work.IsCompleted || _trial is { IsCompleted: false }) return false;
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
        Report(config.Enabled ? "设置已保存，等待自动检查。" : "设置已保存，自动识别已关闭。");
    }

    internal Task<Trial> TestAsync(AnomalyRule rule, byte[]? imported)
    {
        ValidateRule(rule, requireTemplate: imported == null);
        return RunTrial(async token =>
        {
            var template = Prepare(imported ?? _store.ReadTemplate(rule.TemplateFile), token);
            var session = ModuleMessaging.OpenAnomalySession(rule.AccountId, rule.TargetBinding);
            var frame = await session.CaptureAsync(() => true, token).ConfigureAwait(false);
            var image = FramePixels(frame);
            return MatchForTrial(image, template, rule.Threshold, token);
        });
    }

    internal Task<Trial> TestImageAsync(byte[] template, byte[] image, double threshold) => RunTrial(token =>
        Task.FromResult(MatchForTrial(AnomalyStore.Pixels(AnomalyStore.Decode(image)), Prepare(template, token), threshold, token)));

    private static Trial MatchForTrial(AnomalyImage image, AnomalyTemplate template, double threshold, CancellationToken token) =>
        new(AnomalyTemplateMatcher.Find(image, template, threshold, token), image.Width, image.Height);

    private Task<Trial> RunTrial(Func<CancellationToken, Task<Trial>> run)
    {
        lock (_gate)
        {
            if (_stopping || _suspended || _lease == null || _lifetime is not { IsCancellationRequested: false } lifetime)
                throw new InvalidOperationException("模块尚未就绪。");
            if (!_work.IsCompleted || _trial is { IsCompleted: false })
                throw new InvalidOperationException("正在检查会话，请稍后重试。");
            var token = lifetime.Token;
            return _trial = Task.Run(() => run(token), token);
        }
    }

    private void Tick()
    {
        lock (_gate)
        {
            var config = Config;
            if (!config.Enabled || _stopping || _suspended || _lease == null || !_work.IsCompleted || _trial is { IsCompleted: false }
                || _lifetime is not { IsCancellationRequested: false } lifetime || Stopwatch.GetTimestamp() < _nextScan)
                return;
            var token = lifetime.Token;
            _nextScan = Stopwatch.GetTimestamp() + config.IntervalSeconds * Stopwatch.Frequency;
            _work = Task.Run(() => PollAsync(config, token), token);
        }
    }

    private AnomalyConfig? _lastScanConfig;

    private async Task PollAsync(AnomalyConfig config, CancellationToken token)
    {
        bool Armed() => !token.IsCancellationRequested && ReferenceEquals(Config, config);
        if (!ReferenceEquals(_lastScanConfig, config))
        {
            _lastScanConfig = config;
            _detections.Clear();
        }
        foreach (var group in config.Rules.Where(rule => rule.Enabled).GroupBy(rule => (rule.AccountId, rule.TargetBinding)))
        {
            if (!Armed()) return;
            try
            {
                var session = ModuleMessaging.OpenAnomalySession(group.Key.AccountId, group.Key.TargetBinding);
                var frame = await session.CaptureAsync(Armed, token).ConfigureAwait(false);
                long capturedAt = Stopwatch.GetTimestamp();
                var image = FramePixels(frame);
                foreach (var rule in group)
                {
                    if (!Armed()) return;
                    if (!_detections.TryGetValue(rule.Id, out var state)) _detections[rule.Id] = state = new();
                    if (state.Identity != session.Identity)
                    {
                        state.Identity = session.Identity;
                        state.Previous = null;
                        state.Latched = false;
                        state.Triggered = 0;
                    }
                    var template = state.Template ??= Prepare(_store.ReadTemplate(rule.TemplateFile), token);
                    var match = AnomalyTemplateMatcher.Find(image, template, rule.Threshold, token);
                    var previous = state.Previous;
                    long previousAt = state.PreviousAt;
                    state.Previous = match;
                    state.PreviousAt = capturedAt;
                    if (match == null)
                    {
                        state.Latched = false;
                        continue;
                    }
                    if (previous == null || state.Latched ||
                        Stopwatch.GetElapsedTime(previousAt, capturedAt).TotalSeconds > config.IntervalSeconds + 10 ||
                        Math.Abs(match.Value.CenterX - previous.Value.CenterX) > 8 ||
                        Math.Abs(match.Value.CenterY - previous.Value.CenterY) > 8 ||
                        (state.Triggered != 0 && Stopwatch.GetElapsedTime(state.Triggered).TotalSeconds < rule.CooldownSeconds))
                        continue;
                    if (!Armed() || Stopwatch.GetElapsedTime(capturedAt).TotalSeconds > 3) break;
                    state.Latched = true;
                    state.Triggered = Stopwatch.GetTimestamp();
                    if (rule.Actions.Count > 0)
                    {
                        foreach (var other in group)
                            if (other.Id != rule.Id && _detections.TryGetValue(other.Id, out var otherState))
                                otherState.Previous = null;
                        await ExecuteAsync(session, rule, match.Value, frame, Armed, token).ConfigureAwait(false);
                    }
                    Report(rule.Actions.Count == 0 ? $"{rule.Name} · 已命中 · {match.Value.Score:P0}"
                        : $"{rule.Name} · 已命中并执行 {rule.Actions.Count} 项动作 · {match.Value.Score:P0}");
                    ApplicationLog.Write(Id, $"规则 {rule.Id} 已执行 {rule.Actions.Count} 项动作", rule.AccountId);
                    break;
                }
            }
            catch (Exception ex)
            {
                foreach (var rule in group)
                    if (_detections.TryGetValue(rule.Id, out var state)) state.Previous = null;
                if (!Armed()) return;
                Report(ex.Message);
                if (ex is not (InvalidOperationException or OperationCanceledException))
                    ApplicationLog.Write(Id, "检查失败 · " + ex.GetType().Name, group.Key.AccountId);
            }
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
