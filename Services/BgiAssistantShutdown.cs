using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

// One instance per locked installation. Only the update preparation path may stop processes.
internal sealed class BgiAssistantShutdown
{
    // Only a failure to stop an already identified process is retryable.
    // Authorization, ownership and session checks must fail immediately.
    internal sealed class StopFailed(string message, Exception cause) : InvalidOperationException(message, cause);

    private const int MaxRounds = 5;
    private int _rounds;
    private bool _needsConfirmation;
    private bool _checked;

    internal async Task CloseAsync<T>(Func<List<T>> find, Action requireTarget,
        Func<T, CancellationToken, Task> stop, Action<string> log, bool settle, CancellationToken ct)
        where T : IDisposable
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        bool retriedStop = false;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                requireTarget();
                token.ThrowIfCancellationRequested();
                var assistants = find();
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (assistants.Count == 0)
                    {
                        if (!_checked) log("茶包助手未运行，跳过关闭");
                        _checked = true;
                        if (!settle || !_needsConfirmation) return;
                        // BetterGI may relaunch the assistant during its own shutdown.
                        _needsConfirmation = false;
                        await Task.Delay(600, token).ConfigureAwait(false);
                        continue;
                    }
                    if (_rounds >= MaxRounds)
                        throw new InvalidOperationException("茶包助手反复启动，已停止更新。请关闭自动拉起助手的程序后重试。");
                    _checked = true;
                    _needsConfirmation = true;
                    if (++_rounds > 1) log($"再次检测到茶包助手，正在关闭（{_rounds}/{MaxRounds}）。");
                    foreach (var assistant in assistants)
                    {
                        requireTarget();
                        token.ThrowIfCancellationRequested();
                        await stop(assistant, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                    }
                    log($"已确认本轮茶包助手退出（{assistants.Count} 个进程）");
                    // While BetterGI is alive, drain just this snapshot so it can be stopped next.
                    if (!settle) return;
                }
                catch (StopFailed ex) when (!retriedStop && _rounds < MaxRounds)
                {
                    retriedStop = true;
                    log(ex.Message + " 正在重新核对进程后重试。");
                    await Task.Delay(350, token).ConfigureAwait(false);
                }
                finally
                {
                    foreach (var assistant in assistants) assistant.Dispose();
                }
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new InvalidOperationException("15 秒内未能确认茶包助手退出，已停止更新。", ex);
        }
    }
}
