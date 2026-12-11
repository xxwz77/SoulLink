using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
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
        if (!HasFlowEdits)
        {
            if (ApplyGuidePreference()) ConfigStore.Save(_cfg);
            return;
        }

        var choice = ThemedMessage.YesNoCancel(this, "保存", "有未保存的修改，要保存吗？");
        e.Cancel = choice == MessageBoxResult.Cancel || (choice == MessageBoxResult.Yes && !SaveFlow(showMessage: false));
    }

    private FlowValidator.Report ValidateDraft()
        => FlowValidator.Validate(_flow, _cfg, user => _draftBgiPaths.GetValueOrDefault(user));

    private bool SaveFlow(bool showMessage = true)
    {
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
            if (merging && !ThemedMessage.Confirm(this, "保存合并流程",
                "保存后，原流程会暂停并保留。确定保存吗？")) return false;
            if (changed && !FlowRunner.TryEditIdleFlow(_flow.Id, CommitFlowDraft))
            {
                if (_generatedNaturalDraft) LogNaturalDraftStatus("save", 0, "flow_running");
                ThemedMessage.Info(this, "暂时无法保存", "流程正在执行，完成后可以保存。");
                return false;
            }
            if (!changed && CurrentSavedFlow() == null) throw new InvalidOperationException("流程已删除。");

            bool guideChanged = ApplyGuidePreference();
            if (changed || guideChanged) ConfigStore.Save(_cfg);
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
    }

    private void CommitFlowDraft()
    {
        int index = _cfg.Automations.FindIndex(flow => flow.Id == _flow.Id);
        if (index < 0 && _hasSavedFlow) throw new InvalidOperationException("流程已删除。");
        var live = index < 0 ? null : _cfg.Automations[index];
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
        else
        {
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
