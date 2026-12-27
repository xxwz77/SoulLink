using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class FlowEditorWindow
{
    private string _savedDefinition = "";
    private bool _hasSavedFlow;
    private bool _closeWithoutPrompt;
    private bool _saving;
    private bool _showFlowGuide;
    private bool _initialShowFlowGuide;
    private readonly Dictionary<string, (string Owner, bool Before, bool Want)> _todayEdits = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _draftBgiPaths = new(StringComparer.OrdinalIgnoreCase);
    private WorkbenchMergeService.MergeDraft? _mergeDraft;
    private bool? _coopRunEdit;
    private bool _syncingCoopRun;
    private int _coopRunRefreshPosted;

    private bool IsCoopSchedule => CoopMainOnlineRuntime.IsGenerated(_flow) || CoopAlternateOnlinePlan.IsGenerated(_flow);

    internal void ReviewMerge(WorkbenchMergeService.MergeDraft merge)
    {
        _mergeDraft = merge;
        HeaderText.Text = "合并流程图";
        OwnerPicker.IsEnabled = false;
        MergeNoticeText.Text = _flow.Enabled
            ? "保存后原流程会暂停并保留。"
            : "合并流程默认未启用。保存后原流程会暂停并保留。";
        MergeNoticeText.Visibility = Visibility.Visible;
        if (merge.Joint)
        {
            HeaderText.Text = "联合编辑";
            NameBox.IsReadOnly = true;
            EnabledCheck.Visibility = DeleteFlowButton.Visibility = RunNowButton.Visibility = Visibility.Collapsed;
            MergeNoticeText.Text = "大号排程和普通流程分别运行，不能跨两者连线。启停、删除和今日状态请分别编辑。";
            RefreshValidateHint();
        }
    }

    private void BeginFlowDraft(AutomationFlow source, bool isNew)
    {
        _hasSavedFlow = !isNew;
        _showFlowGuide = _initialShowFlowGuide = _cfg.Settings.ShowFlowGuide;
        _treeSavedLiveRevision = isNew ? null : FlowEdits.DefinitionOf(source);
        FlowTreeEditing.Stabilize(_flow);
        _savedDefinition = FlowEdits.DefinitionOf(_flow);
        FlowRunner.TryEditIdleFlow(_flow.Id, () => FlowEdits.ReadRuntime(_flow, _hasSavedFlow ? source : null, DateTime.Now, null));
    }

    private AutomationFlow? CurrentSavedFlow() => _cfg.Automations.Find(flow => flow.Id == _flow.Id);

    private Dictionary<string, bool> PendingToday => _todayEdits
        .Where(change => change.Value.Owner == _flow.AccountId
            && _flow.FindNode(change.Key)?.Kind == FlowNodeKind.Terminate)
        .ToDictionary(change => change.Key, change => change.Value.Want, StringComparer.OrdinalIgnoreCase);

    private bool HasFlowEdits => _coopRunEdit.HasValue || PendingToday.Count != 0 || _draftBgiPaths.Count != 0
        || FlowEdits.DefinitionOf(_flow) != _savedDefinition;

    private void OnCoopScheduleConfigChanged(AppConfig config)
    {
        if (config != _cfg || Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _coopRunRefreshPosted, 1) != 0) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref _coopRunRefreshPosted, 0);
            if (!IsLoaded || _coopRunEdit.HasValue || CurrentSavedFlow() is not { } flow) return;
            bool enabled = flow.Enabled && !flow.Paused;
            if (EnabledCheck.IsChecked == enabled) return;
            _syncingCoopRun = true;
            try { EnabledCheck.IsChecked = enabled; }
            finally { _syncingCoopRun = false; }
            SyncDraftRuntime();
            RefreshDailyState();
        });
    }

    private void StageToday(FlowNode end, bool want, DateTime now)
    {
        bool before = _todayEdits.TryGetValue(end.Id, out var previous) && previous.Owner == _flow.AccountId
            ? previous.Before : !PlcLogic.IsEndComplete(_flow, end, now);
        if (want == before) _todayEdits.Remove(end.Id);
        else _todayEdits[end.Id] = (_flow.AccountId, before, want);
        SyncDraftRuntime();
        // The editor shows the pending choice even while an active scan owns the saved flow.
        PlcLogic.SetEndToday(_flow, end, now, want);
    }

    private void SyncDraftRuntime()
    {
        var now = DateTime.Now;
        var live = CurrentSavedFlow();
        if (live == null || !FlowEdits.SameOwner(_flow, live))
        {
            FlowEdits.ReadRuntime(_flow, live, now, null, PendingToday);
            return;
        }
        FlowRunner.TryEditIdleFlow(_flow.Id, () => FlowEdits.ReadRuntime(_flow, CurrentSavedFlow(), now, null, PendingToday));
    }

    private bool ApplyGuidePreference()
    {
        if (_showFlowGuide == _initialShowFlowGuide) return false;
        _cfg.Settings.ShowFlowGuide = _initialShowFlowGuide = _showFlowGuide;
        return true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _closeWithoutPrompt) return;
        if (_saving) { e.Cancel = true; return; }
        if (!HasFlowEdits)
        {
            if (ApplyGuidePreference()) ConfigStore.Save(_cfg);
            return;
        }

        var choice = ThemedMessage.YesNoCancel(this, "保存", "有未保存的修改，要保存吗？");
        e.Cancel = choice != MessageBoxResult.No;
        if (choice == MessageBoxResult.Yes) _ = Dispatcher.InvokeAsync(() => Save_Click(this, new RoutedEventArgs()));
    }

    private FlowValidator.Report ValidateDraft()
    {
        FlowValidator.Report Validate(AutomationFlow flow)
        {
            var result = FlowValidator.Validate(flow, _cfg, user => _draftBgiPaths.GetValueOrDefault(user));
            HashSet<string?>? recordingTargets = null;
            foreach (var node in flow.Nodes.Where(n => FlowNodeCatalog.IsRecording(n.Type)))
            {
                if (FlowNodeCatalog.RecordingIssue(node, _cfg.Settings.RecordKeepSeconds) is { } issue &&
                    !result.Issues.Any(i => i.Node == node && i.ParamKey == issue.Field))
                    result.Issues.Add(new() { Node = node, IsError = true, Target = "field",
                        ParamKey = issue.Field, Message = "「" + node.Title + "」" + issue.Message });
                if (node.Type == FlowNodeType.ActStopRecording &&
                    FlowActionBinding.ResolveTarget(node, flow.AccountId, _cfg, out _) is { } account)
                {
                    recordingTargets ??= flow.Nodes.Where(n => n.Type == FlowNodeType.ActStartRecording)
                        .Select(n => FlowActionBinding.ResolveTarget(n, flow.AccountId, _cfg, out _)?.Id).ToHashSet();
                    if (!recordingTargets.Contains(account.Id))
                        result.Issues.Add(new() { Node = node, Target = "field", ParamKey = "user",
                            Message = "「停止录制」没有匹配的开始节点，请在同一流程为同一用户添加「开始录制」。" });
                }
            }
            return result;
        }
        if (StandalonePlanEditor && StandalonePlanEditError(CurrentSavedFlow()) is { } restricted)
            return new() { Issues = [new() { IsError = true, Message = restricted }] };
        if (_mergeDraft is not { CompanionId: { } companion } merge) return Validate(_flow);
        var report = new FlowValidator.Report();
        try
        {
            var plan = CurrentSavedFlow() ?? throw new InvalidOperationException("关联排程已删除，请重新选择。");
            var others = _cfg.Automations.Where(f => f.Id != plan.Id && merge.Definitions.ContainsKey(f.Id)).ToList();
            if (others.Count != merge.Definitions.Count - 1) throw new InvalidOperationException("关联流程已变化，请重新选择。");
            var parts = WorkbenchMergeService.Split(_flow, plan, companion, others);
            report.Issues.AddRange(Validate(parts.Plan).Issues);
            report.Issues.AddRange(Validate(parts.Ordinary).Issues);
            foreach (var issue in report.Issues)
                if (issue.Node != null) issue.Node = _flow.FindNode(issue.Node.Id);
        }
        catch (InvalidOperationException ex)
        {
            report.Issues.Add(new FlowValidator.Issue { IsError = true, Message = ex.Message });
        }
        return report;
    }

    private string? StandalonePlanEditError(AutomationFlow? live)
    {
        if (!ReferenceEquals(_cfg, App.Config) || !App.CoopClientAuthorized ||
            _cfg.Accounts is not [var account] || !ReferenceEquals(account, _account) ||
            live == null || live.AccountId != account.Id || _flow.AccountId != account.Id || !CoopMainOnlineRuntime.FlowAvailable(live))
            return "联机权限或当前会话绑定已变更，请重新打开大号排程。";
        if (!CoopMainOnlinePlan.IsStandaloneSupported(_flow)) return CoopMainOnlinePlan.StandaloneUnsupported;
        return null;
    }

    private async Task<bool> SaveFlowAsync(bool showMessage = true)
    {
        if (_saving) return false;
        _saving = true;
        try
        {
            _flow.Name = _flow.DisplayName.Trim();
            bool emptyAfterTreeDelete = _treeRemoved.Count > 0 && _flow.Nodes.Count == 0 && _flow.Edges.Count == 0;
            if (IsCoopSchedule)
            {
                if (emptyAfterTreeDelete) _coopRunEdit = false;
            }
            else _flow.Enabled = !emptyAfterTreeDelete && !ProtectUnsavedNaturalDraft && EnabledCheck.IsChecked == true;
            // Explicitly deleting the last work tree preserves only a disabled empty canvas.
            // No other invalid or incomplete runnable draft may bypass the validator.
            var report = emptyAfterTreeDelete ? new FlowValidator.Report() : ValidateDraft();
            if (report.HasError)
            {
                if (_generatedNaturalDraft) LogNaturalDraftStatus("validation", 0, "save_validation_rejected");
                ThemedMessage.Info(this, "流程不完整", report.ToText());
                return false;
            }

            var saved = CurrentSavedFlow();
            bool changed = !_hasSavedFlow || HasFlowEdits ||
                (_flow.AutoName == true && saved?.Name != _flow.Name);
            bool merging = _mergeDraft != null;
            if (_mergeDraft is { Joint: true, Reopening: false } joint)
            {
                var detail = joint.Definitions.Count > 2
                    ? "普通流程将合并，原普通流程会暂停并保留。"
                    : "两边保留各自的启停状态和运行进度。";
                if (!ThemedMessage.Confirm(this, "保存联合画布", "大号排程独立运行。" + detail +
                    "以后可以在普通流程上点击「联合编辑」。确定保存吗？")) return false;
            }
            else if (_mergeDraft is { Joint: false } && !ThemedMessage.Confirm(this, "保存合并流程",
                "保存后，原流程会暂停并保留。确定保存吗？")) return false;
            AutomationFlow? committed = null;
            var oldPaths = _draftBgiPaths.Keys.ToDictionary(user => user, BgiPathResolver.GetPath);
            if (changed) IsEnabled = false;
            bool accepted;
            try
            {
                accepted = !changed || await FlowRunner.SaveEditAsync(_cfg, _flow.Id, _mergeDraft?.ReservedIds ?? [],
                    () => committed = CommitFlowDraft());
            }
            catch
            {
                foreach (var path in oldPaths)
                    if (BgiPathResolver.GetPath(path.Key) == _draftBgiPaths[path.Key])
                        BgiDataCenter.SetPath(path.Key, path.Value, save: false);
                throw;
            }
            if (!accepted)
            {
                if (_generatedNaturalDraft) LogNaturalDraftStatus("save", 0, "flow_running");
                ThemedMessage.Info(this, "暂时无法保存", "流程正在执行，完成后可以保存。");
                return false;
            }
            if (!changed && CurrentSavedFlow() == null) throw new InvalidOperationException("流程已删除。");

            bool guideChanged = ApplyGuidePreference();
            if (committed != null) FinishFlowDraft(committed);
            if (guideChanged) ConfigStore.Save(_cfg);
            if (_generatedNaturalDraft) LogNaturalDraftStatus("save", 1, changed || guideChanged ? "save_requested" : "no_change");
            UnlockSavedNaturalDraft();
            SyncDraftRuntime();
            RefreshDailyState();
            if (showMessage) ThemedMessage.Info(this, "提示", (merging ? "合并流程已保存，原流程已暂停。" : "流程已保存。")
                + (report.Issues.Count > 0 ? "\n" + report.ToText() : ""));
            return true;
        }
        catch (Exception ex)
        {
            if (_generatedNaturalDraft) LogNaturalDraftStatus("save", 0, "failed");
            ThemedMessage.Info(this, "保存失败", ex.Message);
            return false;
        }
        finally { _saving = false; IsEnabled = true; }
    }

    private AutomationFlow CommitFlowDraft()
    {
        int index = _cfg.Automations.FindIndex(flow => flow.Id == _flow.Id);
        if (index < 0 && _hasSavedFlow) throw new InvalidOperationException("流程已删除。");
        var live = index < 0 ? null : _cfg.Automations[index];
        if (StandalonePlanEditor && StandalonePlanEditError(live) is { } restricted)
            throw new InvalidOperationException(restricted);
        if (live != null && _treeSavedLiveRevision != null && FlowEdits.DefinitionOf(live) != _treeSavedLiveRevision)
            throw new InvalidOperationException("流程已在其他窗口或设备上修改，请重新打开后编辑。");
        if (_treeRemoved.Count > 0 && live != null)
        {
            string? blocker = _treeSavedLiveRevision == null ? "原流程状态已变，请重新打开。"
                : !FlowEdits.SameOwner(_flow, live) ? "不能在同一次保存中改账号归属并删除工作树。"
                : FlowTreeEditing.ValidateSavedDeletion(live, _treeSavedLiveRevision, _treeRemoved);
            if (blocker != null) throw new InvalidOperationException(blocker);
        }
        FlowTreeEditing.Stabilize(_flow);
        var pending = PendingToday;
        var now = DateTime.Now;
        var merge = _mergeDraft;
        var saved = merge == null
            ? FlowEdits.Commit(_flow, live, now, null, pending)
            : WorkbenchMergeService.Commit(_cfg, _flow, merge);
        if (IsCoopSchedule && live != null)
        {
            saved.Enabled = live.Enabled;
            if (live.CoopSoloRetry is { } retry)
                saved.CoopSoloRetry = merge == null && _coopRunEdit == null && _draftBgiPaths.Count == 0
                    ? retry.Edit(live, saved, now) : null;
            if (_coopRunEdit is { } enabled)
            {
                saved.Enabled = saved.Nodes.Count > 0;
                saved.Paused = !enabled;
                if (enabled) saved.PauseReason = "";
                saved.ResetScheduleScan();
            }
        }
        if (pending.Count > 0)
        {
            var paths = PlcLogic.ConnectedPaths(saved);
            foreach (var (endId, wanted) in pending)
            {
                if (merge != null && saved.FindNode(endId) is { } end)
                    PlcLogic.SetEndToday(saved, end, now, wanted);
                FlowRunLifecycle.ClearPath(saved, paths[endId]);
            }
        }
        foreach (var path in _draftBgiPaths) BgiDataCenter.SetPath(path.Key, path.Value, save: false);
        if (merge == null)
        {
            if (index < 0) _cfg.Automations.Add(saved);
            else _cfg.Automations[index] = saved;
        }
        return saved;
    }

    private void FinishFlowDraft(AutomationFlow saved)
    {
        if (_mergeDraft != null)
        {
            _mergeDraft.Saved = true;
            _mergeDraft = null;
            HeaderText.Text = "自动化流程";
            OwnerPicker.IsEnabled = true;
            MergeNoticeText.Visibility = Visibility.Collapsed;
        }
        _hasSavedFlow = true;
        _coopRunEdit = null;
        _savedDefinition = FlowEdits.DefinitionOf(_flow);
        _treeSavedLiveRevision = FlowEdits.DefinitionOf(saved);
        _treeRemoved.Clear();
        _treeRemarksChanged = false;
        _treeUndo = null;
        RefreshTreeChoices();
        _todayEdits.Clear();
        _draftBgiPaths.Clear();
    }

    private string DraftBgiPath(string user) => _draftBgiPaths.GetValueOrDefault(user) ?? BgiPathResolver.GetPath(user);

    private bool IsDraftBgiBound(string user) => _draftBgiPaths.ContainsKey(user) || BgiPathResolver.IsPinned(user);

    private BgiAccountData DraftBgiData(string user) => _draftBgiPaths.TryGetValue(user, out var path)
        ? BgiDataCenter.ReadFiles(user, path) : BgiDataCenter.Get(user);

    private void StageBgiPath(string user, string path)
    {
        string normalized = BgiPathResolver.Normalize(path);
        if (BgiPathResolver.IsPinned(user)
            && string.Equals(BgiPathResolver.GetPath(user), normalized, StringComparison.OrdinalIgnoreCase))
            _draftBgiPaths.Remove(user);
        else _draftBgiPaths[user] = normalized;
    }
}
