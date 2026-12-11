using System;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.ModuleSdk;

namespace SoulLink.CommunityRuntime;

internal sealed class CommunityModuleProcess : IAsyncDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);
    private readonly AnonymousPipeServerStream _input;
    private readonly AnonymousPipeServerStream _output;
    private readonly AppContainerLauncher _launcher;
    private readonly bool _statusAllowed;
    private readonly bool _eventAllowed;
    private readonly SemaphoreSlim _requests = new(1, 1);
    private readonly object _lifecycle = new();
    private Task? _stop;
    private Task? _cleanup;
    internal bool IsClosed
    {
        get { lock (_lifecycle) return _cleanup != null; }
    }

    private CommunityModuleProcess(AnonymousPipeServerStream input, AnonymousPipeServerStream output,
        AppContainerLauncher launcher, ModulePackageManifest manifest)
    {
        _input = input;
        _output = output;
        _launcher = launcher;
        _statusAllowed = Array.IndexOf(manifest.Capabilities, ModuleCapabilities.StatusPage) >= 0;
        _eventAllowed = Array.IndexOf(manifest.Capabilities, ModuleCapabilities.TaskCompleted) >= 0;
    }

    internal static async Task<CommunityModuleProcess> StartAsync(string runnerPath, string packageDirectory,
        ModulePackageManifest manifest, CancellationToken cancellationToken = default)
    {
        manifest.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        runnerPath = Path.GetFullPath(runnerPath);
        packageDirectory = Path.GetFullPath(packageDirectory);
        var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        AnonymousPipeServerStream? output = null;
        AppContainerLauncher? launcher = null;
        CommunityModuleProcess? module = null;
        try
        {
            output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            launcher = await Task.Run(() => AppContainerLauncher.Launch(runnerPath, packageDirectory, input, output,
                cancellationToken), cancellationToken).ConfigureAwait(false);
            input.DisposeLocalCopyOfClientHandle();
            output.DisposeLocalCopyOfClientHandle();
            module = new CommunityModuleProcess(input, output, launcher, manifest);
            await module.RequestAsync(ModuleWireKinds.Initialize, new ModuleContext(manifest.Id, manifest.Version),
                StartTimeout, cancellationToken).ConfigureAwait(false);
            return module;
        }
        catch
        {
            if (module is not null)
                await module.CloseAsync().ConfigureAwait(false);
            else
            {
                launcher?.Dispose();
                input.Dispose();
                output?.Dispose();
            }
            throw;
        }
    }

    internal async Task<ModuleStatusPage> GetStatusPageAsync(CancellationToken cancellationToken = default)
    {
        if (!_statusAllowed)
            throw new InvalidOperationException("社区模块未获得状态页权限。");

        var message = await RequestAsync(ModuleWireKinds.Status, new { }, RequestTimeout, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var page = message.ReadPayload<ModuleStatusPage>();
            page.Validate();
            return page;
        }
        catch (InvalidDataException)
        {
            await CloseAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal async Task OnTaskCompletedAsync(ModuleTaskCompletedEvent task, CancellationToken cancellationToken = default)
    {
        if (!_eventAllowed)
            return;

        await RequestAsync(ModuleWireKinds.TaskCompleted, task, RequestTimeout, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ModuleWireMessage> RequestAsync<T>(string kind, T payload, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        lock (_lifecycle)
        {
            if (_cleanup is not null || (_stop is not null && kind != ModuleWireKinds.Stop))
                throw new ObjectDisposedException(nameof(CommunityModuleProcess));
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await _requests.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                var request = ModuleWireMessage.Create(kind, Guid.NewGuid().ToString("N"), payload);
                var exchange = ExchangeAsync(request, deadline.Token);
                try
                {
                    return await exchange.WaitAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException or JsonException or ObjectDisposedException)
                {
                    uint? exitCode = _launcher.TryGetExitCode();
                    // Anonymous-pipe I/O may still wait for its peer after cancellation.
                    // Exit the job before closing the streams. Observe any pending I/O failure.
                    await CloseAsync().ConfigureAwait(false);
                    _ = ObserveAsync(exchange);
                    if (exitCode is not null && ex is IOException)
                        throw new IOException($"社区模块运行器提前退出，退出码 0x{exitCode:X8}。", ex);
                    throw;
                }
            }
            finally
            {
                _requests.Release();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("社区模块操作超时。");
        }
    }

    private static async Task ObserveAsync(Task exchange)
    {
        try { await exchange.ConfigureAwait(false); }
        catch (Exception) { }
    }

    private async Task<ModuleWireMessage> ExchangeAsync(ModuleWireMessage request, CancellationToken cancellationToken)
    {
        await ModuleWire.WriteAsync(_input, request, cancellationToken).ConfigureAwait(false);
        var response = await ModuleWire.ReadAsync(_output, cancellationToken).ConfigureAwait(false);
        if (response is null)
            throw new EndOfStreamException("社区模块进程在返回结果前退出。");
        if (response.RequestId != request.RequestId)
            throw new InvalidDataException("社区模块返回了错误的请求标识。");
        return response.Kind switch
        {
            ModuleWireKinds.Result => response,
            ModuleWireKinds.Error => throw new InvalidOperationException("社区模块报告操作失败。"),
            _ => throw new InvalidDataException("社区模块返回了未知消息类型。"),
        };
    }

    internal Task StopAsync(CancellationToken cancellationToken = default)
    {
        lock (_lifecycle)
            return _cleanup ?? (_stop ??= Task.Run(() => StopCoreAsync(cancellationToken)));
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RequestAsync(ModuleWireKinds.Stop, new { }, StopTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or InvalidOperationException or
            OperationCanceledException or TimeoutException)
        {
            // Even a suspended or unresponsive module is terminated by closing the job.
        }
        finally
        {
            await CloseAsync().ConfigureAwait(false);
        }
    }

    private Task CloseAsync()
    {
        lock (_lifecycle)
        {
            return _cleanup ??= Task.Run(() =>
            {
                try { _launcher.Dispose(); }
                finally
                {
                    _input.Dispose();
                    _output.Dispose();
                }
            });
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}
