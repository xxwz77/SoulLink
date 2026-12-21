using System;
#if COOP_DOGFOOD_MODULE
using System.Collections.Generic;
#endif
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

#if COOP_DOGFOOD_MODULE
using SoulLink.Services;
namespace SoulLink.Services.CoopDispatch;
#else
namespace SoulLink.Services;

internal enum BgiDragonStart { Waiting, Started, GameMinimized, Failed, Cancelled, Unavailable }
#endif
#if COOP_DOGFOOD_MODULE

internal enum BgiDispatchedGroupState { AwaitingStart, Running, Completed, Failed, Stopped, Superseded, Unavailable, StartupFailed }

internal readonly record struct BgiDispatchedGroupStatus(BgiDispatchedGroupState State,
    DateTime? StartedAt = null, DateTime? EndedAt = null, bool WasCompleted = false, bool TaskStarted = false);
#endif

/// <summary>
/// Identifies a public BetterGI task from ordered lifecycle events from its official loggers.
/// Each named child in a one-dragon run requires a one-dragon dispatch followed by its group start.
/// </summary>
internal sealed class BgiPublicTaskLog(int processId, DateTime processStartUtc, DateTime now, bool hasBeginning,
#if COOP_DOGFOOD_MODULE
    BgiActiveTaskKind? expectedKind = null, string expectedName = "", string? completionGroup = null,
    DateTimeOffset? dispatchedGroupAt = null, string? dispatchedHostUid = null)
#else
    BgiActiveTaskKind? expectedKind = null, string expectedName = "", string? completionGroup = null,
    int? dragonSession = null)
#endif
{
    private const string LegacyDragonLogger = "BetterGenshinImpact.ViewModel.Pages.OneDragonFlowViewModel";
    private const string DragonLogger = "BetterGenshinImpact.GameTask.OneDragon.OneDragonTask";
    private const string ScriptLogger = "BetterGenshinImpact.Service.ScriptService";
    private const string ScriptControlLogger = "BetterGenshinImpact.ViewModel.Pages.ScriptControlViewModel";
    private const string RunnerLogger = "BetterGenshinImpact.GameTask.TaskRunner";
    private const string HotkeyLogger = "BetterGenshinImpact.ViewModel.Pages.HotKeyPageViewModel";
    private const string ControlLogger = "BetterGenshinImpact.GameTask.Common.TaskControl";
    private const string DragonConfig = "启用一条龙配置";
    private const string GroupSequence = "开始连续执行选中配置组";
    private static readonly Regex Scope = new(
        @"^\[(?<role>Primary|ChildSession):S(?<session>\d+):P(?<pid>\d+):T\d+\]\s*", RegexOptions.Compiled);
    private static readonly Regex GroupDispatch = new(
        @"^配置组任务执行\s*[:：]\s*\d+/\d+$", RegexOptions.Compiled);
    private static readonly Regex ScriptStart = new(
        @"^→\s*开始执行(?:JS脚本|键鼠脚本|地图追踪任务|shell)\s*[:：]\s*(?<name>.+)$", RegexOptions.Compiled);

    private string _dragon = "", _dragonId = "", _group = "", _groupId = "", _script = "";
    private string? _groupSequence;
    private bool _sequenceRunnerObserved, _sequenceHasSeenGroup;
    private DateTime _childDispatchAt;
    private bool _running, _standaloneKnown = hasBeginning;
    private string _logger = "", _lastFile = "", _startedGroup = "";
    private bool _current, _groupExecuted, _dragonExecuted, _dragonFailed;
    private DateTime _at;
    private string? _scope, _selectedScope;
#if COOP_DOGFOOD_MODULE
    private List<BgiCoopSeatLogLine>? _dispatchCoopLines;
#endif

    internal DateTime? CompletedAt { get; private set; }
    internal bool VerifiedExecution { get; private set; }
    private bool _scoped, _dragonScoped, _groupScoped;
#if COOP_DOGFOOD_MODULE
    internal BgiDispatchedGroupStatus DispatchedGroup { get; private set; }
#else
    internal BgiDragonStart DragonStart { get; private set; }
#endif

    internal BgiActiveTask? ActiveTask
    {
        get
        {
            if (!_running || _group.Length == 0) return null;
            if (_dragon.Length > 0)
                return new(BgiActiveTaskKind.OneDragon, _dragon, _group, _dragonId + "/" + _groupId);
            return _standaloneKnown
                ? new(BgiActiveTaskKind.Group, _group, _script, _groupId)
                : null;
        }
    }

    internal void Read(BgiLogBatch batch, string path, long offset)
    {
        string file = Path.GetFileName(path);
        if (file != _lastFile)
        {
            _lastFile = file;
            _logger = "";
            _current = false;
        }
        foreach (var line in batch.Lines)
        {
            string text = line.Text;
            string? message = text;
            if (line.Timestamp is { Success: true } stamp)
            {
                _current = batch.TryWallTime(stamp, out _at)
                    && _at.ToUniversalTime() >= processStartUtc && _at <= (expectedKind == null ? now : batch.Now).AddSeconds(2);
                var header = text.AsSpan(stamp.Length).Trim();
                _scope = null;
                _scoped = false;
                if (header.StartsWith("[", StringComparison.Ordinal))
                {
                    var scope = Scope.Match(header.ToString());
                    _scoped = scope.Success;
                    _current &= scope.Success && int.TryParse(scope.Groups["pid"].ValueSpan, out int pid) && pid == processId;
#if COOP_DOGFOOD_MODULE
                    if (_current && dispatchedGroupAt.HasValue) _scope = scope.Value.TrimEnd();
#else
                    if (_current && dragonSession.HasValue && int.TryParse(scope.Groups["session"].ValueSpan, out int session)
                        && session == dragonSession) _scope = scope.Value.TrimEnd();
#endif
                    header = scope.Success ? header[scope.Length..] : ReadOnlySpan<char>.Empty;
                }

#if !COOP_DOGFOOD_MODULE
                if (dragonSession.HasValue) _current &= _scope != null && (_selectedScope == null || _scope == _selectedScope);
#endif
                // BGI files use a logger header followed by a message. Accept inline bodies with the same trusted logger.
                int separator = header.IndexOfAny(' ', '\t');
                _logger = separator < 0 ? header.ToString() : header[..separator].ToString();
                message = separator < 0 ? null : header[(separator + 1)..].Trim().ToString();
            }

            if (_current && !string.IsNullOrWhiteSpace(message))
            {
                Observe(_logger, message.Trim(), line, file, offset, _at);
#if !COOP_DOGFOOD_MODULE
                if (dragonSession.HasValue && DragonStart == BgiDragonStart.Waiting)
                    ObserveDragonStart(_logger, message.Trim());
#endif
            }
            offset += Encoding.UTF8.GetByteCount(line.Raw) + 1;
        }
    }

    private void Observe(string logger, string message, BgiLogBatchLine line, string file, long offset, DateTime at)
    {
#if COOP_DOGFOOD_MODULE
        if (dispatchedGroupAt is { } dispatched) ObserveDispatchedGroup(logger, message, line, at, dispatched);
#endif
        if (logger is DragonLogger or LegacyDragonLogger)
        {
            if (message.StartsWith(DragonConfig, StringComparison.Ordinal)
                && message.Length > DragonConfig.Length && message[DragonConfig.Length] is ':' or '：')
            {
                ClearGroup();
                _dragonScoped = _scoped;
                _dragon = message[(DragonConfig.Length + 1)..].Trim().Trim('"');
                _dragonExecuted = _dragonFailed = false;
                ClearStartedGroup();
                _dragonId = MakeId(file, offset);
                _standaloneKnown = false;
                ClearSequence();
            }
            else if (message is "一条龙和配置组任务结束" or "一条龙在启动阶段被取消" or "任务被取消，退出执行"
                or "没有配置,退出执行!" or "没有配置组任务,退出执行!")
            {
                if (message == "一条龙和配置组任务结束") FinishDragon(at);
                ClearDragon();
            }
            else if (message.StartsWith("配置组任务执行", StringComparison.Ordinal) && GroupDispatch.IsMatch(message))
            {
                ClearGroup();
                if (_dragon.Length > 0) _childDispatchAt = at;
                else _standaloneKnown = false;
            }
            else if (message.StartsWith("一条龙任务执行", StringComparison.Ordinal)
                || message.StartsWith("执行配置组任务时失败", StringComparison.Ordinal))
            {
                if (message.StartsWith("执行配置组任务时失败", StringComparison.Ordinal)) _dragonFailed = true;
                else if (_dragon.Length > 0)
                {
                    _dragonExecuted = true;
                    if (_scoped && _dragonScoped && expectedKind == BgiActiveTaskKind.OneDragon && _dragon == expectedName)
                        VerifiedExecution = true;
                }
                ClearGroup();
                if (message.StartsWith("一条龙任务执行", StringComparison.Ordinal) && _dragon.Length == 0)
                    _standaloneKnown = false;
            }
            else if (message.StartsWith("一条龙执行失败", StringComparison.Ordinal) ||
                message.StartsWith("一条龙前置动作未成功", StringComparison.Ordinal)) _dragonFailed = true;
            return;
        }

        if (logger == ScriptControlLogger && message.StartsWith(GroupSequence, StringComparison.Ordinal)
            && message.Length > GroupSequence.Length && message[GroupSequence.Length] is ':' or '：')
        {
            ClearDragon();
            _groupSequence = message[(GroupSequence.Length + 1)..].Trim().Trim('"');
            return;
        }

        if ((logger == HotkeyLogger && BgiLogParser.IsStopHotkey(message))
            || (logger == ControlLogger && message == "启动等待已取消，未开始执行任务"))
        {
            ClearDragon();
            return;
        }

        if (logger == RunnerLogger)
        {
            string runnerMessage = message.StartsWith("→ ", StringComparison.Ordinal) ? message[2..].Trim('"') : message;
            if (runnerMessage == "任务启动！")
            {
                _running = _group.Length > 0;
                if (_running) _groupExecuted = true;
                if (_scoped && _groupScoped && _running && expectedKind == BgiActiveTaskKind.Group && _dragon.Length == 0 && _group == expectedName)
                    VerifiedExecution = true;
                if (_groupSequence != null && !_sequenceHasSeenGroup) _sequenceRunnerObserved = true;
            }
            else if (runnerMessage == "一条龙任务结束")
            {
                FinishDragon(at);
                ClearDragon();
            }
            else if (runnerMessage == "任务结束" || message.StartsWith("任务中断", StringComparison.Ordinal)
                || message.StartsWith("任务启动失败", StringComparison.Ordinal))
            {
                if (runnerMessage != "任务结束")
                {
                    _dragonFailed = true;
                    ClearStartedGroup();
                }
                ClearGroup();
                if (_sequenceRunnerObserved && _groupSequence?.Contains(',') != true) ClearSequence();
            }
            return;
        }

        if (logger != ScriptLogger) return;
        if (message.StartsWith("取消执行配置组", StringComparison.Ordinal))
        {
            _dragonFailed = true;
            ClearStartedGroup();
            ClearGroup();
            return;
        }
        if (line.GroupEvent is { } group)
        {
            if (group.Kind == BgiGroupEventKind.Start && BgiLogParser.ValidGroupName(group.Name))
            {
                ClearStartedGroup();
                if (_groupSequence != null) _sequenceHasSeenGroup = true;
                // This short lived dispatch is consumed by exactly one ScriptService group start.
                bool valid = _dragon.Length > 0
                    ? _childDispatchAt != default && at >= _childDispatchAt && at - _childDispatchAt <= TimeSpan.FromSeconds(90)
                    : _standaloneKnown && (_groupSequence == null || (!_groupSequence.Contains(',')
                        && _groupSequence.Equals(group.Name, StringComparison.Ordinal)));
                ClearGroup();
                if (valid)
                {
                    _groupScoped = _scoped;
                    _group = group.Name;
                    _groupId = MakeId(file, offset);
                    _startedGroup = group.Name;
                }
            }
            else if (group.Kind == BgiGroupEventKind.Cancel
                || (group.Kind != BgiGroupEventKind.Start && group.Name.Equals(_group, StringComparison.Ordinal)))
            {
                ClearGroup();
            }
            if (group.Kind == BgiGroupEventKind.Finish && group.Name == _startedGroup && _groupExecuted)
            {
                if (expectedKind == BgiActiveTaskKind.Group && _dragon.Length == 0 && group.Name == expectedName)
                    CompletedAt ??= at;
                else if (_dragon.Length != 0)
                {
                    _dragonExecuted = true;
                    if (expectedKind == BgiActiveTaskKind.OneDragon && _dragon == expectedName &&
                        !_dragonFailed && group.Name == completionGroup) CompletedAt ??= at;
                }
                ClearStartedGroup();
            }
            else if (group.Kind is BgiGroupEventKind.Fail or BgiGroupEventKind.Cancel or BgiGroupEventKind.Interrupt)
            {
                _dragonFailed = true;
                ClearStartedGroup();
            }
            return;
        }

        if (_group.Length == 0) return;
        if (message.StartsWith("→ 开始执行", StringComparison.Ordinal) && ScriptStart.Match(message) is { Success: true } script)
        {
            _running = true;
            _groupExecuted = true;
            if (_scoped && _groupScoped && expectedKind == BgiActiveTaskKind.Group && _dragon.Length == 0 && _group == expectedName)
                VerifiedExecution = true;
            _script = script.Groups["name"].Value.Trim().Trim('"');
        }
        else if (message.StartsWith("→ 脚本执行结束", StringComparison.Ordinal))
        {
            _script = "";
        }
    }

#if !COOP_DOGFOOD_MODULE
    // The launch receipt belongs to the first selection in this new process. A later
    // manual run, including one with the same name, cannot confirm a failed request.
    private void ObserveDragonStart(string logger, string message)
    {
        bool dragon = logger is DragonLogger or LegacyDragonLogger;
        if (dragon && message.StartsWith(DragonConfig, StringComparison.Ordinal) &&
            message.Length > DragonConfig.Length && message[DragonConfig.Length] is ':' or '：')
        {
            if (_selectedScope != null || _dragon.Length == 0 || expectedName.Length != 0 && _dragon != expectedName)
                DragonStart = BgiDragonStart.Unavailable;
            else _selectedScope = _scope;
            return;
        }
        if (_selectedScope == null) return;
        if (logger == ControlLogger && message.StartsWith("游戏启动准备失败，未开始执行任务", StringComparison.Ordinal))
            DragonStart = message.Contains("游戏窗口不能最小化", StringComparison.Ordinal)
                ? BgiDragonStart.GameMinimized : BgiDragonStart.Failed;
        else if (dragon && (message.StartsWith("一条龙执行失败", StringComparison.Ordinal) ||
            message.StartsWith("一条龙前置动作未成功", StringComparison.Ordinal) ||
            message is "没有配置,退出执行!" or "没有配置组任务,退出执行!"))
            DragonStart = BgiDragonStart.Failed;
        else if ((dragon && message is "一条龙在启动阶段被取消" or "任务被取消，退出执行") ||
            (logger == ControlLogger && message == "启动等待已取消，未开始执行任务") ||
            (logger == HotkeyLogger && BgiLogParser.IsStopHotkey(message)))
            DragonStart = BgiDragonStart.Cancelled;
        else if (_dragon.Length == 0 || _dragonFailed)
            DragonStart = BgiDragonStart.Unavailable;
        else if (_running || (dragon && _dragonExecuted && Regex.IsMatch(message, @"^一条龙任务执行\s*[:：]\s*\d+/\d+$")))
            DragonStart = BgiDragonStart.Started;
    }
#else
    private void ObserveDispatchedGroup(string logger, string message, BgiLogBatchLine line, DateTime at, DateTimeOffset dispatched)
    {
        var group = DispatchedGroup;
        if (group.State == BgiDispatchedGroupState.Superseded) return;

        // A selection is not proof that the runner started. Only a scoped, exact selection
        // followed by this process's startup failure can authorize a new attempt.
        if (at < dispatched.LocalDateTime) return;
        if (logger == ScriptControlLogger && message.StartsWith(GroupSequence, StringComparison.Ordinal))
        {
            if (_selectedScope != null || group.State != BgiDispatchedGroupState.AwaitingStart ||
                message.Length <= GroupSequence.Length || message[GroupSequence.Length] is not (':' or '：') ||
                message[(GroupSequence.Length + 1)..].Trim().Trim('"') != expectedName)
                DispatchedGroup = group with { State = BgiDispatchedGroupState.Superseded };
            else _selectedScope = _scope;
            return;
        }
        if (group.State == BgiDispatchedGroupState.AwaitingStart && _selectedScope != null && _scope == _selectedScope &&
            logger == ControlLogger && message.StartsWith("游戏启动准备失败，未开始执行任务", StringComparison.Ordinal))
        {
            DispatchedGroup = group with { State = BgiDispatchedGroupState.StartupFailed, EndedAt = at };
            return;
        }
        if (group.State == BgiDispatchedGroupState.Running &&
            ((logger == RunnerLogger && message is "任务启动！" or "→ 任务启动！" or "→ \"任务启动！\"") ||
             (logger == ScriptLogger && ScriptStart.IsMatch(message))))
            DispatchedGroup = group = group with { TaskStarted = true };

        bool groupStart = logger == ScriptLogger && line.GroupEvent is { Kind: BgiGroupEventKind.Start };
        if (groupStart)
        {
            var start = line.GroupEvent!.Value;
            DispatchedGroup = group.State == BgiDispatchedGroupState.AwaitingStart && at <= dispatched.LocalDateTime.AddMinutes(_selectedScope != null && _scope == _selectedScope ? 7 : 2) &&
                start.Name == expectedName && start.ScriptCount > 0 && _dragon.Length == 0 && _standaloneKnown
                ? new(BgiDispatchedGroupState.Running, at)
                : group with { State = BgiDispatchedGroupState.Superseded };
            if (DispatchedGroup.State == BgiDispatchedGroupState.Running && dispatchedHostUid != null)
                _dispatchCoopLines = [new(new DateTimeOffset(at).ToUnixTimeMilliseconds(), expectedName, message)];
            return;
        }
        if ((logger is DragonLogger or LegacyDragonLogger && message.StartsWith(DragonConfig, StringComparison.Ordinal)) ||
            (logger == RunnerLogger && group.EndedAt.HasValue &&
                message is "任务启动！" or "→ 任务启动！" or "→ \"任务启动！\""))
        {
            DispatchedGroup = group with { State = BgiDispatchedGroupState.Superseded };
            return;
        }

        // Keep watching for a replacement above, but a stop during idle time
        // cannot revoke the completed dispatch or move its end timestamp.
        if (group.State == BgiDispatchedGroupState.Completed) return;

        if ((logger == HotkeyLogger && BgiLogParser.IsStopHotkey(message)) ||
            (logger == ControlLogger && message == "启动等待已取消，未开始执行任务") ||
            (logger == ScriptLogger && message.StartsWith("取消执行配置组", StringComparison.Ordinal)) ||
            (logger == RunnerLogger && message.StartsWith("任务中断", StringComparison.Ordinal)) ||
            (group.State == BgiDispatchedGroupState.Running && line.IsInterruptionSignal))
        {
            DispatchedGroup = group with { State = BgiDispatchedGroupState.Stopped, EndedAt = at };
            return;
        }

        if (group.State == BgiDispatchedGroupState.Running && (line.CoopProhibited ||
            (logger == ScriptLogger && BgiLogParser.IsCoopProhibitionException(message))))
        {
            DispatchedGroup = group with { State = BgiDispatchedGroupState.Stopped, EndedAt = at };
            return;
        }

        if (group.State == BgiDispatchedGroupState.Running && _dispatchCoopLines is { } coop && BgiLogParser.IsNativeCoopEvent(message))
        {
            // A noisy or ambiguous log cannot provide affirmative completion evidence.
            if (coop.Count >= 4096)
            {
                DispatchedGroup = group with { State = BgiDispatchedGroupState.Superseded };
                _dispatchCoopLines = null;
                return;
            }
            coop.Add(new(new DateTimeOffset(at).ToUnixTimeMilliseconds(), expectedName, message));
        }

        if (group.State != BgiDispatchedGroupState.Running || logger != ScriptLogger ||
            line.GroupEvent is not { } terminal || terminal.Name != expectedName || at < group.StartedAt) return;
        if (terminal.Kind == BgiGroupEventKind.Finish && _dispatchCoopLines is { } observed && dispatchedHostUid != null)
        {
            var outcome = BgiLogParser.ReadNativeCoopSeat(observed, dispatched.ToUnixTimeMilliseconds(), expectedName, dispatchedHostUid);
            _dispatchCoopLines = null;
            if (outcome.RosterCanceled || outcome.HostFailure != BgiCoopHostFailure.None)
            {
                DispatchedGroup = group with
                {
                    State = outcome.RosterCanceled ? BgiDispatchedGroupState.Stopped : BgiDispatchedGroupState.Failed,
                    EndedAt = at,
                };
                return;
            }
        }
        DispatchedGroup = terminal.Kind switch
        {
            BgiGroupEventKind.Finish when _groupExecuted => group with
                { State = BgiDispatchedGroupState.Completed, EndedAt = at, WasCompleted = true },
            BgiGroupEventKind.Fail when terminal.Result.Equals("Failed", StringComparison.OrdinalIgnoreCase) =>
                group with { State = BgiDispatchedGroupState.Failed, EndedAt = at },
            _ => group with { State = BgiDispatchedGroupState.Stopped, EndedAt = at },
        };
    }

#endif
    private void ClearGroup()
    {
        _group = _groupId = _script = "";
        _running = false;
        _childDispatchAt = default;
    }

    private void ClearDragon()
    {
        ClearGroup();
        ClearStartedGroup();
        _dragon = _dragonId = "";
        ClearSequence();
        _standaloneKnown = true;
    }

    private void ClearStartedGroup()
    {
        _startedGroup = "";
        _groupExecuted = false;
    }

    private void FinishDragon(DateTime at)
    {
        if (completionGroup == null && expectedKind == BgiActiveTaskKind.OneDragon && _dragon == expectedName && _dragonExecuted && !_dragonFailed)
            CompletedAt ??= at;
    }

    private void ClearSequence()
    {
        _groupSequence = null;
        _sequenceRunnerObserved = _sequenceHasSeenGroup = false;
    }

    private static string MakeId(string file, long offset) => file + ":" + offset.ToString(CultureInfo.InvariantCulture);
}
