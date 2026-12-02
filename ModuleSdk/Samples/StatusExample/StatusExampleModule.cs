using System.Globalization;
using SoulLink.ModuleSdk;

namespace SoulLink.StatusExample;

public sealed class StatusExampleModule : IDesktopModule
{
    private readonly object _gate = new();
    private int _completedCount;
    private ModuleTaskCompletedEvent? _latest;

    public ValueTask InitializeAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _completedCount = 0;
            _latest = null;
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask<ModuleStatusPage> GetStatusPageAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(new ModuleStatusPage("任务状态",
            [
                new("收到完成事件", _completedCount.ToString(CultureInfo.InvariantCulture)),
                new("最近任务", _latest?.TaskName ?? "尚无事件"),
                new("结果", _latest?.Outcome switch
                {
                    ModuleTaskOutcome.Succeeded => "成功",
                    ModuleTaskOutcome.Failed => "失败",
                    ModuleTaskOutcome.Canceled => "已取消",
                    ModuleTaskOutcome.Unknown => "未知",
                    _ => "—"
                }),
                new("完成时间", _latest?.CompletedAt.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture) ?? "—")
            ]));
        }
    }

    public ValueTask OnTaskCompletedAsync(ModuleTaskCompletedEvent task, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _latest = task;
            _completedCount++;
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
