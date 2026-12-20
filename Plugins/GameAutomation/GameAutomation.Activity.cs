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
        new(this, accountId, job);

    private sealed class ExecutionActivity(GameAutomation owner, string accountId, Job job)
    {
        private readonly string run = Guid.NewGuid().ToString("N");
        private readonly string task = ExecutionDiagnostics.Task(job);
        private ExecutionRecords? records;
        private readonly HashSet<string> emitted = new(StringComparer.Ordinal);
        private readonly int? sessionId = AccountStateCenter.Get(accountId)?.SessionId;
        private string phase = "dispatch";
        private string phaseDescription = ExecutionDiagnostics.Phase("dispatch")!;
        internal string? ErrorCode { get; private set; }
        private string? node;
        private string? nodeCode;
        private bool terminal;

        internal bool Connected { get; private set; }

        internal void Dispatched(string? verifiedUser)
        {
            if (job.ExitOnly || string.IsNullOrWhiteSpace(verifiedUser)) return;
            if (records != null) return;
            records = new(verifiedUser, job, run, SessionTag);
            records.Begin();
        }

        internal void Stage(string code)
        {
            if (terminal) return;
            string? guestLeg = job.Seat != 0 ? ExecutionRecords.StartingGuestLeg(code) : null;
            string? description = guestLeg ?? ExecutionDiagnostics.Phase(code);
            if (description == null) return;
            if (guestLeg != null || code.StartsWith("route-", StringComparison.Ordinal) ||
                code.StartsWith("guest-route-", StringComparison.Ordinal)) node = nodeCode = null;
            if (code.StartsWith("node-", StringComparison.Ordinal)) { node = description; nodeCode = code; }
            records?.Phase(code, description);
            phase = code;
            phaseDescription = description;
            Connected |= code == "worker";
            if (code is "pot-move-retry" or "pot-face-retry" or "pot-replay" ||
                code.StartsWith("solo-retry-", StringComparison.Ordinal) || emitted.Add(code))
                Write(code, description);
        }

        internal void WorkerDiagnostic(string value)
        {
            const string failure = "failure:";
            if (value.StartsWith(failure, StringComparison.Ordinal))
            {
                string code = value[failure.Length..];
                if (ExecutionDiagnostics.Reason(code) != null) ErrorCode = code;
            }
            else
            {
                records?.Diagnostic(value);
                Stage(value);
            }
        }

        internal void Complete()
        {
            if (terminal) return;
            terminal = true;
            const string result = "执行完成";
            Persist("Finished", result);
            Write("finished", result);
        }

        internal void Fail(string code)
        {
            if (terminal) return;
            terminal = true;
            bool stopped = code is "stopped" or "stopped-auth" or "stopped-module" or "stopped-request";
            if (!stopped) code = ErrorCode ?? code;
            string result = stopped ? "执行停止" : "执行失败";
            string reason = ExecutionDiagnostics.Reason(code) ?? ExecutionDiagnostics.Reason("failed")!;
            string context = node != null && !phase.StartsWith("node-", StringComparison.Ordinal) ? node + " · " : "";
            string detail = $"{context}{phaseDescription} · {reason}";
            Persist(stopped ? "Stopped" : "Failed", detail, code);
            Write(stopped ? "stopped" : "failed", result, detail, code);
        }

        private void Persist(string status, string detail, string? code = null)
        {
            try { records?.Persist(status, detail, code); }
            catch (Exception error)
            {
                ApplicationLog.Write("app",
                    $"module={owner.Id} task={task} run={run} event=record-error reason={error.GetType().Name}", SessionTag);
            }
        }

        private string? SessionTag => sessionId is > 0
            ? "session-" + sessionId.Value.ToString(CultureInfo.InvariantCulture) : null;

        private void Write(string eventCode, string result, string? reason = null, string? failureCode = null)
        {
            ApplicationLog.Write("app", $"module={owner.Id} task={task} run={run} event={eventCode} phase={phase}" +
                (nodeCode == null || nodeCode == phase ? "" : $" node={nodeCode}") +
                (failureCode == null ? "" : $" reason={failureCode}"), SessionTag);
            if (!owner.activities.TryGetValue((accountId, task), out var observer)) return;
            try { observer.Report(result, reason); }
            catch (Exception) { /* Activity subscribers do not control the task. */ }
        }
    }
}
