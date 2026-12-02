using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;

namespace SoulLink.Plugins.Experimental;

public sealed partial class ExperimentalPlugin
{
    async Task<BgiUpdater.UpdateTask?> IExperimentalBgi.CaptureAsync(BgiEditorRuntime.Target target, int processId,
        long started, Action<string> log, CancellationToken ct)
    {
        string prefix = "│ [" + target.User + "] ";
        var observed = await BgiUpdater.ReadUpdateExecutionAsync(target, processId, started, ct).ConfigureAwait(false);
        if (observed.Task is { } execution)
        {
            string source = execution.FromLog ? "（运行日志）" : "（实时状态）";
            if (execution.OneDragon)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(execution.CurrentStep))
                        throw new InvalidDataException("没有确认正在执行的一条龙项目");
                    using var config = target.OpenDragon(execution.Name);
                    var continuation = BgiDragonContinuation.Capture(config, execution.Name, execution.CurrentStep);
                    var task = new BgiUpdater.UpdateTask(target, execution, continuation);
                    log(prefix + "已记录" + task.Label + source + "的待执行任务：" + string.Join(" → ", continuation.RemainingNames));
                    return task;
                }
                catch (Exception ex) when (ex is EditorFault or IOException or InvalidDataException or UnauthorizedAccessException
                    or System.Text.Json.JsonException)
                {
                    log(prefix + "跳过一条龙任务恢复：" + ex.Message);
                }
            }
            else
            {
                var task = new BgiUpdater.UpdateTask(target, execution, null);
                string step = string.IsNullOrWhiteSpace(execution.CurrentStep)
                    ? "" : "，当前项目「" + execution.CurrentStep + "」";
                log(prefix + "已记录" + task.Label + source + step + "，更新成功后将重新启动");
                return task;
            }
        }
        else if (observed.Note is { } note) log(prefix + note);
        return null;
    }
}
