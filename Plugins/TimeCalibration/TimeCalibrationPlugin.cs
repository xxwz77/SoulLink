using System.IO;
using System.Text.Json;
using System.Windows;
using SoulLink.Services;

namespace SoulLink.Plugins.TimeCalibration;

public sealed class TimeCalibrationPlugin : ISoulLinkDesktopPlugin
{
    private const int PollSeconds = 15;
    private readonly Func<TimeCalibrationCoordinator> _createCoordinator;
    private CancellationTokenSource? _lifetime;
    private TimeCalibrationCoordinator? _coordinator;
    private IDisposable? _tick;
    private Task _poll = Task.CompletedTask;
    private Task _command = Task.CompletedTask;
    private bool _suspended;

    public TimeCalibrationPlugin() : this(() => new TimeCalibrationCoordinator()) { }

    internal TimeCalibrationPlugin(Func<TimeCalibrationCoordinator> createCoordinator)
        => _createCoordinator = createCoordinator;

    public string Id => "time-calibration";
    internal TimeCalibrationStatus? Status { get; private set; }
    internal string? Error { get; private set; }
    internal event Action? Changed;

    public void Start()
    {
        if (_lifetime != null) return;
        _suspended = false;
        _lifetime = new();
        _coordinator = _createCoordinator();
        _tick = TickHub.Register("系统时间校准", PollSeconds, Poll);
        Poll();
    }

    public async Task StopAsync()
    {
        if (_lifetime is not { } lifetime) return;
        var coordinator = _coordinator;
        _tick?.Dispose();
        _tick = null;
        _suspended = true;
        lifetime.Cancel();
        Changed = null;
        try { await Task.WhenAll(_poll, _command); }
        finally
        {
            coordinator?.Dispose();
            lifetime.Dispose();
            _coordinator = null;
            _lifetime = null;
            Status = null;
            Error = null;
        }
    }

    public bool TrySuspendForUpdate()
    {
        if (!_poll.IsCompleted || !_command.IsCompleted) return false;
        _suspended = true;
        return true;
    }

    public void ResumeAfterFailedUpdate() => _suspended = false;

    public FrameworkElement CreateLobbyView() => new TimeCalibrationView(this);

    public void SetLobbyViewActive(FrameworkElement view, bool active)
    {
        if (view is TimeCalibrationView content) content.SetActive(active);
    }

    private void Poll()
    {
        if (_suspended || !_poll.IsCompleted || !_command.IsCompleted || _coordinator is not { } coordinator ||
            _lifetime is not { IsCancellationRequested: false } lifetime) return;
        _poll = PollAsync(coordinator, lifetime.Token);
    }

    private async Task PollAsync(TimeCalibrationCoordinator coordinator, CancellationToken token)
    {
        try
        {
            var progress = new Progress<TimeCalibrationStatus>(status =>
            {
                if (!token.IsCancellationRequested) Publish(status);
            });
            var status = await Task.Run(() => coordinator.PollAsync(progress, token), token);
            if (!token.IsCancellationRequested) Publish(status);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested) PublishError(error);
        }
    }

    internal Task<string> SaveAsync(TimeCalibrationSettings settings, long expectedRevision)
        => StartCommand((coordinator, token) => Task.FromResult(coordinator.Save(settings, expectedRevision, token)));

    internal Task<string> RunNowAsync(TimeSyncSource source)
        => StartCommand((coordinator, token) => coordinator.RunManuallyAsync(source, token));

    private Task<string> StartCommand(Func<TimeCalibrationCoordinator, CancellationToken, Task<TimeCalibrationCommand>> action)
    {
        if (_suspended || _coordinator is not { } coordinator || _lifetime is not { IsCancellationRequested: false } lifetime)
            return Task.FromResult("时间校准模块已停用。");
        if (!_command.IsCompleted) return Task.FromResult("正在处理上一项操作，请稍候。");
        var command = ExecuteCommandAsync(() => action(coordinator, lifetime.Token), lifetime.Token);
        _command = command;
        return command;
    }

    private async Task<string> ExecuteCommandAsync(Func<Task<TimeCalibrationCommand>> command, CancellationToken token)
    {
        try
        {
            var result = await Task.Run(command, token);
            if (token.IsCancellationRequested) return "操作已取消。";
            Publish(result.Status);
            return result.Feedback;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return "操作已取消。"; }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested) PublishError(error);
            return Error ?? "操作已取消。";
        }
    }

    private void Publish(TimeCalibrationStatus status)
    {
        if (Status is not null && status.State.Revision < Status.State.Revision) return;
        if (Status == status && Error == null) return;
        if (Status != null && status.State.LastResult is { } result && result != Status.State.LastResult)
            ApplicationLog.Write(Id, $"operation=sync source={result.Source} automatic={result.Automatic} success={result.Success}");
        if (Status != null && status.State.SettingsRevision != Status.State.SettingsRevision)
            ApplicationLog.Write(Id, $"operation=settings result=updated automatic={status.State.Settings.Automatic}");
        Status = status;
        Error = null;
        Changed?.Invoke();
    }

    private void PublishError(Exception error)
    {
        string message = error switch
        {
            UnauthorizedAccessException => "无法访问本机时间校准设置，请检查管理员权限。",
            JsonException or InvalidDataException => "本机时间校准设置无法读取。",
            IOException => "无法读写本机时间校准设置，请稍后再试。",
            _ => "校准运行失败，请稍后再试。"
        };
        if (Error == message) return;
        Error = message;
        ApplicationLog.Write(Id, $"operation=calibration result=failed reason={error.GetType().Name}");
        LogBus.Warn("系统时间校准", message);
        Changed?.Invoke();
    }
}
