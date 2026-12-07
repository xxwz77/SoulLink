using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Plugins.FreeRdp;

internal sealed class RdpHardwareAdapterProbe
{
    private const string FileName = "SoulLink.FreeRdp.GraphicsProbe.exe";
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private Task<RdpHardwareDecodeAdapters>? _running;
    private bool _stopped;

    internal Task<RdpHardwareDecodeAdapters> GetAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<RdpHardwareDecodeAdapters>(cancellationToken);
        lock (_gate)
        {
            if (_stopped || !RdpRenderClient.IsHardwarePackaged)
                return Task.FromResult(RdpHardwareDecodeAdapters.None);
            if (_running == null || _running.IsCompleted)
                _running = Task.Run(() => ProbeAsync(_lifetime.Token));
            return _running.WaitAsync(cancellationToken);
        }
    }

    internal async Task StopAsync()
    {
        Task? probe;
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true;
            probe = _running;
        }
        _lifetime.Cancel();
        if (probe != null) await probe.ConfigureAwait(false);
        _lifetime.Dispose();
    }

    private static async Task<RdpHardwareDecodeAdapters> ProbeAsync(CancellationToken lifetime)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        string? directory = null;
        Process? probe = null;
        try
        {
            await using var resource = typeof(RdpHardwareAdapterProbe).Assembly.GetManifestResourceStream(FileName)
                ?? throw new InvalidDataException("FreeRDP 图形检测组件缺失。");
            directory = Directory.CreateTempSubdirectory("SoulLink-RdpRender-Probe-").FullName;
            string executable = Path.Combine(directory, FileName);
            await using (var file = new FileStream(executable, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             4096, FileOptions.Asynchronous))
                await resource.CopyToAsync(file, limit.Token).ConfigureAwait(false);

            limit.Token.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                WorkingDirectory = directory
            };
            probe = Process.Start(start) ?? throw new InvalidOperationException("无法启动 FreeRDP 图形检测。");
            string? result = await probe.StandardOutput.ReadLineAsync(limit.Token).ConfigureAwait(false);
            await probe.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            if (probe.ExitCode == 0)
                return result switch
                {
                    "SOULLINK_RDP_ADAPTERS=3" => RdpHardwareDecodeAdapters.Integrated | RdpHardwareDecodeAdapters.Discrete,
                    "SOULLINK_RDP_ADAPTERS=2" => RdpHardwareDecodeAdapters.Discrete,
                    "SOULLINK_RDP_ADAPTERS=1" => RdpHardwareDecodeAdapters.Integrated,
                    _ => RdpHardwareDecodeAdapters.None
                };
            ApplicationLog.Write("RDP", $"FreeRDP 图形检测异常结束 · 进程 PID {probe.Id} · 退出码 {probe.ExitCode}");
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            if (!lifetime.IsCancellationRequested)
                ApplicationLog.Write("RDP", "FreeRDP 图形检测超时");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ApplicationLog.Write("RDP", $"FreeRDP 图形检测失败 · {error.GetType().Name}");
        }
        finally
        {
            if (probe != null)
            {
                try
                {
                    if (!probe.HasExited)
                    {
                        probe.Kill();
                        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                        await probe.WaitForExitAsync(cleanup.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                    or OperationCanceledException) { }
                probe.Dispose();
            }
            if (directory != null && !RdpRenderClient.TryDeleteDirectory(directory))
                ApplicationLog.Write("RDP", "FreeRDP 图形检测临时目录清理失败");
        }
        return RdpHardwareDecodeAdapters.None;
    }
}
