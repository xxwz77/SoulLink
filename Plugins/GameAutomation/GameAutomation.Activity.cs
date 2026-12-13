using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using SoulLink.CoopSeat;
using SoulLink.Services;

namespace SoulLink.Plugins.GameAutomation;

public sealed partial class GameAutomation
{
    private readonly ConcurrentDictionary<(string Account, string Task), ActivitySubscription> activities = new();

    private IDisposable? ObserveActivity(string accountId, string task, Action<string, string?> report)
    {
        if (string.IsNullOrWhiteSpace(accountId) || !ExecutionDiagnostics.KnownTask(task))
            throw new ArgumentException("轻量执行器日志订阅无效。");
        var subscription = new ActivitySubscription(this, (accountId, task), report);
        return activities.TryAdd((accountId, task), subscription) ? subscription : null;
    }

    private sealed class ActivitySubscription(GameAutomation owner, (string Account, string Task) key,
        Action<string, string?> report) : IDisposable
    {
        internal void Report(string result, string? reason) => report(result, reason);

        public void Dispose() => owner.activities.TryRemove(new(key, this));
    }

    private ExecutionActivity CreateActivity(string accountId, Job job) =>
        new(this, accountId, ExecutionDiagnostics.Task(job));

    private sealed class ExecutionActivity(GameAutomation owner, string accountId, string task)
    {
        private readonly string run = Guid.NewGuid().ToString("N");
        private readonly HashSet<string> emitted = new(StringComparer.Ordinal);
        private readonly int? sessionId = AccountStateCenter.Get(accountId)?.SessionId;
        private string phase = "dispatch";
        private string? errorCode;
        private bool terminal;

        internal bool Connected { get; private set; }

        internal void Stage(string code)
        {
            if (terminal || ExecutionDiagnostics.Phase(code) is not { } description) return;
            phase = code;
            Connected |= code == "worker";
            if (emitted.Add(code)) Write(code, description);
        }

        internal void WorkerDiagnostic(string value)
        {
            const string failure = "failure:";
            if (value.StartsWith(failure, StringComparison.Ordinal))
            {
                string code = value[failure.Length..];
                if (ExecutionDiagnostics.Reason(code) != null) errorCode = code;
            }
            else Stage(value);
        }

        internal void Complete()
        {
            if (terminal) return;
            terminal = true;
            Write("finished", "执行完成");
        }

        internal void Fail(string code)
        {
            if (terminal) return;
            terminal = true;
            code = code == "stopped" ? code : errorCode ?? code;
            string result = code == "stopped" ? "执行停止" : "执行失败";
            string reason = ExecutionDiagnostics.Reason(code) ?? ExecutionDiagnostics.Reason("failed")!;
            Write(code == "stopped" ? "stopped" : "failed", result,
                $"{ExecutionDiagnostics.Phase(phase)} · {reason}", code);
        }

        private void Write(string eventCode, string result, string? reason = null, string? failureCode = null)
        {
            string? session = sessionId is > 0 ? "session-" + sessionId.Value.ToString(CultureInfo.InvariantCulture) : null;
            ApplicationLog.Write("app", $"module={owner.Id} task={task} run={run} event={eventCode} phase={phase}" +
                (failureCode == null ? "" : $" reason={failureCode}"), session);
            if (!owner.activities.TryGetValue((accountId, task), out var observer)) return;
            try { observer.Report(result, reason); }
            catch (Exception) { /* Activity subscribers do not control the task. */ }
        }
    }
}
