using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class FlowEditorWindow
{
    private readonly List<NaturalAutomationDraft.ClarificationChoice> _naturalAnswers = [];
    private NaturalAutomationDraft.Plan? _naturalPreview;
    private (NaturalAutomationDraft.TimeReview Change, string Definition)? _naturalTimeReview;
    private int _naturalInputVersion;
    private bool _naturalBusy;
    private bool _generatedNaturalDraft;
    private bool _generatedDraftSaved;
    private bool ProtectUnsavedNaturalDraft => _generatedNaturalDraft && !_generatedDraftSaved;

    private void NaturalInput_Changed(object sender, TextChangedEventArgs e) => InvalidateNaturalPreview();

    private void InvalidateNaturalPreview(bool keepAnswers = false)
    {
        if (!keepAnswers) _naturalAnswers.Clear();
        if (NaturalClarificationBox != null)
        {
            NaturalClarificationBox.ItemsSource = null;
            NaturalClarificationBox.Visibility = Visibility.Collapsed;
        }
        ++_naturalInputVersion;
        _naturalPreview = null;
        _naturalTimeReview = null;
        _naturalTreeReview = null;
        if (NaturalOpenButton == null || NaturalPreviewText == null) return;
        NaturalOpenButton.IsEnabled = false;
        NaturalOpenButton.Content = "打开未启用草稿";
        NaturalOpenButton.ToolTip = "只在新编辑窗口打开，不保存、不执行，也不改当前流程。";
        NaturalPreviewText.Text = "";
    }

    private void NaturalCloseHelp_Click(object sender, RoutedEventArgs e)
    {
        NaturalHelp.IsExpanded = false;
        NaturalInput.Focus();
    }

    private void NaturalClarification_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_naturalBusy || NaturalClarificationBox.SelectedItem is not NaturalAutomationDraft.ClarificationChoice choice)
            return;
        _naturalAnswers.Add(choice);
        NaturalPreview_Click(sender, e);
    }

    private async Task<(NaturalAutomationDraft.Plan? Plan, string Message, bool PendingContract,
        NaturalAutomationDraft.Clarification? Clarification)> BuildNaturalPlanAsync(string prompt)
    {
        var busyStatus = NaturalAutomationDraft.ParseBusySkip(prompt, out var busy, out var busyError);
        if (busyStatus == NaturalAutomationDraft.ParseDisposition.Rejected) return (null, busyError, false, null);
        if (busy != null) prompt = busy.InitialPrompt;
        // Snapshots only identifiers/captions from configured local accounts.
        // Do not use pending BGI path edits or change the current draft/configuration.
        var live = _cfg.Accounts.Where(a => a != null).ToArray();
        var accounts = live.Select(a => new NaturalAutomationDraft.Target(a.Id, a.UserName, a.Caption)).ToArray();
        // Read only this account's supported single shortcuts, and only non-secret review fields.
        string selected = _account.Id;
        var answers = _naturalAnswers.ToArray();
        var target = NaturalAutomationDraft.ShortcutTarget(prompt, accounts, selected, answers);
        var owner = target == null ? null : live.SingleOrDefault(account => account.Id == target.Id);
        NaturalAutomationDraft.Shortcut[] choices = owner == null ? [] : FlowActionBinding.Choices(_cfg, owner)
            .Select(action => new NaturalAutomationDraft.Shortcut(action.Id, action.Name,
                action.StopBgiFirst, action.CloseGenshin, action.StopWaitSeconds, action.BgiQueueMode.ToString())).ToArray();
        return await Task.Run(() =>
        {
            try
            {
                NaturalAutomationDraft.Clarification? question = null;
                NaturalAutomationDraft.TryPlan(prompt, accounts, selected,
                    account => BgiDataCenter.ListConfigs(account.User, "ScriptGroup"),
                    DateTime.Now, out var plan, out var error,
                    account => account.Id == target?.Id ? choices : [],
                    account =>
                    {
                        // One shared account snapshot serves both exact-name searches.
                        var snapshot = BgiDataCenter.Get(account.User);
                        return new NaturalAutomationDraft.Catalog(snapshot.ScriptGroups, snapshot.OneDragonConfigs);
                    }, answers, ask: value => question = value);
                if (busy != null && plan != null)
                {
                    var review = NaturalAutomationDraft.ReviewBusySkip(plan, busy, out var reviewError);
                    return (null, review?.Preview ?? reviewError, review != null, null);
                }
                return (plan, error, false, question);
            }
            catch
            {
                // Do not show a machine path or reveal another account's data.
                return (null, "读取任务目录失败，请检查所选账号的 BetterGI 配置。", false, null);
            }
        });
    }

    private async void NaturalPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_naturalBusy) return;
        InvalidateNaturalPreview(keepAnswers: true);
        try
        {
            if (PreviewNaturalTimeChange() || TryPreviewNaturalTreeRemoval(NaturalInput.Text)) return;
        }
        catch (Exception)
        {
            NaturalPreviewText.Text = "无法生成本次预览，草稿未修改。请重新输入或手动选择。";
            return;
        }
        int version = _naturalInputVersion;
        _naturalBusy = true;
        NaturalPreviewButton.IsEnabled = false;
        try
        {
            var result = await BuildNaturalPlanAsync(NaturalInput.Text);
            if (!IsLoaded || version != _naturalInputVersion) return;
            _naturalPreview = result.Plan;
            NaturalPreviewText.Text = result.Plan?.Preview ?? result.Clarification?.Question ?? result.Message;
            NaturalOpenButton.IsEnabled = result.Plan != null;
            if (result.Clarification is { } clarification)
            {
                NaturalClarificationBox.ItemsSource = clarification.Choices;
                NaturalClarificationBox.Visibility = Visibility.Visible;
                NaturalClarificationBox.Focus();
            }
            LogNaturalDraftStatus("parse", result.Clarification?.Choices.Length ??
                (result.Plan != null || result.PendingContract ? 1 : 0),
                result.Clarification != null ? "clarification" : result.PendingContract ? "waiting_for_idle_dispatch_contract"
                : result.Plan != null ? "review_ready" : "no_plan");
        }
        finally { NaturalPreviewButton.IsEnabled = true; _naturalBusy = false; }
    }

    private async void NaturalOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_naturalBusy || ApplyNaturalTimeChange() || OpenReviewedNaturalTree() || _naturalPreview is not { } reviewed) return;
        int version = _naturalInputVersion;
        _naturalBusy = true;
        NaturalPreviewButton.IsEnabled = NaturalOpenButton.IsEnabled = false;
        try
        {
            // Same live bindings and timetable must still validate after review.
            var result = await BuildNaturalPlanAsync(NaturalInput.Text);
            if (!IsLoaded || version != _naturalInputVersion) return;
            if (result.Plan is not { } current || !current.SameAs(reviewed))
            {
                InvalidateNaturalPreview();
                NaturalPreviewText.Text = result.Plan == null ? result.Message : "账号、配置组或时间已变化，请重新生成并检查预览。";
                LogNaturalDraftStatus("validation", 0, "preview_changed");
                return;
            }
            var account = current.Accounts[0];
            var owner = _cfg.Accounts.SingleOrDefault(a => a?.Id == account.Id);
            var flow = NaturalAutomationDraft.ToFlow(current, DateTime.Now);
            if (owner == null || !current.Accounts.All(target =>
            {
                var actionTarget = new FlowNode();
                actionTarget.Set("user", target.User);
                var live = FlowActionBinding.ResolveTarget(actionTarget, flow.AccountId, _cfg, out _);
                return live != null && live.Id == target.Id && live.UserName == target.User &&
                    live.Caption == target.Caption;
            }))
            {
                InvalidateNaturalPreview();
                NaturalPreviewText.Text = "目标账号已变更，请重新预览。";
                return;
            }
            if (flow.Nodes.Where(node => node.Type == FlowNodeType.ActRunAction)
                .Any(node => FlowActionBinding.Resolve(node, flow.AccountId, _cfg, out _, out _) == null))
            {
                InvalidateNaturalPreview();
                NaturalPreviewText.Text = "快捷动作已变更，请重新生成预览。";
                return;
            }
            var structure = FlowValidator.ValidateStructure(flow);
            if (structure.HasError)
            {
                InvalidateNaturalPreview();
                NaturalPreviewText.Text = structure.ToText();
                LogNaturalDraftStatus("validation", 0, "invalid_graph");
                return;
            }

            // Separate in-memory draft. Do not touch the parent canvas and do not
            // call SaveFlow or FlowRunner in this generating path.
            var editor = new FlowEditorWindow(flow, owner, _cfg, isNew: true) { Owner = this };
            editor.ProtectNaturalDraft();
            LogNaturalDraftStatus("validation", 1, "disabled_draft_opened");
            InvalidateNaturalPreview();
            editor.ShowDialog();
        }
        catch
        {
            InvalidateNaturalPreview();
            NaturalPreviewText.Text = "无法打开新草稿，原流程未改动。 Could not open the new draft.";
        }
        finally { NaturalPreviewButton.IsEnabled = true; _naturalBusy = false; }
    }

    private bool PreviewNaturalTimeChange()
    {
        var status = NaturalAutomationDraft.ReviewTimeChange(NaturalInput.Text,
            ProtectUnsavedNaturalDraft ? _flow : null, DateTime.Now, out var review, out var error);
        if (status == NaturalAutomationDraft.ParseDisposition.NoMatch) return false;
        if (review == null)
        {
            NaturalPreviewText.Text = error;
            LogNaturalDraftStatus("time_edit_parse", 0, "no_unique_node");
            return true;
        }
        _naturalTimeReview = (review, FlowEdits.DefinitionOf(_flow));
        NaturalPreviewText.Text = $"{review.Description}\n{review.Before} → {review.After}\n确认后只修改当前草稿的定时节点。";
        NaturalOpenButton.Content = "确认改时刻";
        NaturalOpenButton.ToolTip = "在当前未保存草稿中修改这个时刻。";
        NaturalOpenButton.IsEnabled = true;
        LogNaturalDraftStatus("time_edit_parse", 1, "review_ready");
        return true;
    }

    private bool ApplyNaturalTimeChange()
    {
        if (_naturalTimeReview is not { } reviewed) return false;
        InvalidateNaturalPreview();
        if (!ProtectUnsavedNaturalDraft || FlowEdits.DefinitionOf(_flow) != reviewed.Definition ||
            !NaturalAutomationDraft.ApplyTimeChange(NaturalInput.Text, _flow, DateTime.Now, reviewed.Change))
        {
            NaturalPreviewText.Text = "草稿或原时刻已变化，请重新预览。";
            LogNaturalDraftStatus("validation", 0, "time_edit_stale");
            return true;
        }
        RefreshWorkTreeGraph();
        if (_flow.FindNode(reviewed.Change.NodeId) is { } node) Canvas.Select(node);
        NaturalPreviewText.Text = $"草稿时刻已改为 {reviewed.Change.After}。需要保留时请保存草稿。";
        LogNaturalDraftStatus("validation", 1, "time_edit_applied_to_draft");
        return true;
    }

    private static void LogNaturalDraftStatus(string stage, int candidates, string result) =>
        ApplicationLog.Write("app", $"feature=natural_automation stage={stage} candidates={candidates} result={result}");

    private void ProtectNaturalDraft()
    {
        _generatedNaturalDraft = true;
        HeaderText.Text = "语句生成的自动化草稿";
        EnabledCheck.IsChecked = false;
        EnabledCheck.IsEnabled = false;
        RunNowButton.IsEnabled = false;
        NaturalDraftSafety.Text = "请检查并编辑节点。第一次保存仍未启用，之后可另行启用。";
        NaturalDraftSafety.Visibility = Visibility.Visible;
    }

    private void UnlockSavedNaturalDraft()
    {
        if (!ProtectUnsavedNaturalDraft) return;
        _generatedDraftSaved = true;
        EnabledCheck.IsEnabled = true;
        RunNowButton.IsEnabled = true;
        NaturalDraftSafety.Text = "已保存为未启用流程。需要运行时，请单独启用并保存。";
    }
}
