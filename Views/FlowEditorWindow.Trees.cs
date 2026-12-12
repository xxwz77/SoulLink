using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class FlowEditorWindow
{
    private readonly HashSet<string> _treeRemoved = new(StringComparer.OrdinalIgnoreCase);
    private TreeUndoState? _treeUndo;
    private string? _treeSavedLiveRevision;
    private bool _refreshingTrees;
    private bool _treeRemarksChanged;
    private FlowTreeEditing.Review? _naturalTreeReview;

    private sealed record TreeUndoState(FlowTreeEditing.Restore Restore, string[] PreviousRemoved,
        Dictionary<string, (string Owner, bool Before, bool Want)> RemovedTodayEdits, bool? OldEnabledCheck);
    private FlowTreeEditing.Tree? SelectedWorkTree =>
        (TreePicker?.SelectedItem as ComboBoxItem)?.Tag as FlowTreeEditing.Tree;

    private void ShowTreeTools_Click(object sender, RoutedEventArgs e)
    {
        TreeTools.IsExpanded = true;
        if (SelectedWorkTree == null && Canvas.SelectedNode is { } node)
            PickWorkTreeFromNode(node);
        TreePicker.Focus();
    }

    private void PickWorkTreeFromNode(FlowNode node)
    {
        if (TreeTools?.IsExpanded != true) return;
        var matches = FlowTreeEditing.Read(_flow).Trees
            .Where(tree => tree.NodeIds.Contains(node.Id, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 1) RefreshTreeChoices(matches[0].Id);
    }

    private void RefreshTreeChoices(string? wanted = null)
    {
        if (TreePicker == null || _flow == null || _refreshingTrees) return;
        var rows = FlowTreeEditing.Read(_flow);
        var previous = SelectedWorkTree?.Id;
        var current = wanted ?? previous;
        _refreshingTrees = true;
        try
        {
            TreePicker.Items.Clear();
            foreach (var row in rows.Trees)
            {
                var choice = new ComboBoxItem
                {
                    Tag = row,
                    Content = row.Display + " · " + row.NodeIds.Length + " 个模块" +
                        " · #" + row.Anchor[..Math.Min(6, row.Anchor.Length)] +
                        (row.Combined ? " · 连接冲突" : "")
                };
                TreePicker.Items.Add(choice);
                if (string.Equals(current, row.Id, StringComparison.OrdinalIgnoreCase))
                    TreePicker.SelectedItem = choice;
            }
        }
        finally { _refreshingTrees = false; }
        Canvas.ShowTreeRemarks(rows.Trees.Where(row => row.Remark != null).Select(row => (row.Anchor, row.Remark!)));
        ReadSelectedTree(rows.Error);
    }

    private void TreePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingTrees || _flow == null) return;
        ReadSelectedTree();
        if (SelectedWorkTree is { } row) LocateTree(row);
    }

    private void LocateTree(FlowTreeEditing.Tree row)
    {
        if (_flow.FindNode(row.Anchor) is { } node)
            Canvas.BringIntoView(new Rect(node.X, Math.Max(0, node.Y - 20), FlowCanvas.NodeW, FlowCanvas.NodeH + 20));
    }

    private void ReadSelectedTree(string error = "")
    {
        if (TreeRemark == null || TreeStatus == null) return;
        var row = SelectedWorkTree;
        Canvas.ShowTreeSelection(row?.NodeIds ?? []);
        TreeRemark.Text = row?.Remark ?? "";
        TreeRenameButton.IsEnabled = TreeDeleteButton.IsEnabled = row != null;
        TreeUndoButton.IsEnabled = _treeUndo is { } undo && FlowTreeEditing.CanUndo(_flow, undo.Restore);
        TreeStatus.Text = error.Length > 0 ? error
            : row?.Combined == true ? FlowTreeEditing.CombinedError
            : _treeRemoved.Count > 0 ? "已从草稿移除。保存前原流程不变、不执行。"
            : row == null ? "请选择一棵工作树，或在画布点选其中一个模块。"
            : "备注可留空。备注和删除都要另点保存。";
    }

    private void TreeRename_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedWorkTree is not { } selected) return;
        var prior = FlowEdits.DefinitionOf(_flow);
        if (!FlowTreeEditing.TryRename(_flow, selected.Id, TreeRemark.Text, out var id, out var error))
        {
            TreeStatus.Text = error; return;
        }
        if (prior != FlowEdits.DefinitionOf(_flow)) _treeRemarksChanged = true;
        RefreshTreeChoices(id);
        TreeStatus.Text = "备注仅更新到草稿。保存后生效。";
    }

    private void TreeDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_mergeDraft?.Joint == true) { TreeStatus.Text = "请在单独编辑流程时删除工作树。"; return; }
        if (SelectedWorkTree is not { } row) return;
        FlowTreeEditing.TryReview(_flow, row.Id, out var review, out var error);
        if (review == null) { TreeStatus.Text = error; return; }
        PresentTreeDeletion(review, error);
    }

    private void PresentTreeDeletion(FlowTreeEditing.Review review, string error)
    {
        if (error.Length == 0 && !FlowTreeEditing.CanApply(_flow, review))
        {
            TreeStatus.Text = "工作树已变化，请重新预览。"; return;
        }
        TreeTools.IsExpanded = true;
        RefreshTreeChoices(review.Tree.Id);
        LocateTree(review.Tree);
        var preview = BuildTreeDeleteDialog(review, error);
        preview.Owner = this;
        if (!CompleteTreeReview(review, preview.ShowDialog(), out string failure) && failure.Length != 0)
            TreeStatus.Text = failure;
    }

    private Window BuildTreeDeleteDialog(FlowTreeEditing.Review review, string error)
    {
        bool allowed = error.Length == 0;
        var preview = new Window
        {
            Title = allowed ? "确认删除工作树" : "工作树删除预览",
            Width = 470, SizeToContent = SizeToContent.Height, MaxHeight = 600,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false
        };
        preview.SetResourceReference(BackgroundProperty, "DialogSurface");
        preview.SetResourceReference(ForegroundProperty, "TextPrimary");
        var body = new StackPanel { Margin = new Thickness(16) };
        body.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = (allowed ? "下列内容将从当前草稿移除。确认不会保存或执行。" : error)
                + (allowed && _flow.Nodes.Count == review.Tree.NodeIds.Length
                    ? "\n这是最后一棵工作树。若继续保存，将保留空画布并停用本流程。" : "")
        });
        var listing = new TextBox
        {
            IsReadOnly = true, Text = TreeReviewText(review), TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 295, MinHeight = 100,
            Margin = new Thickness(0, 8, 0, 8)
        };
        AutomationProperties.SetName(listing, "工作树删除详细清单");
        body.Children.Add(listing);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = allowed ? "取消" : "关闭", IsCancel = true, IsDefault = true,
            Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(4, 0, 4, 0) };
        controls.Children.Add(cancel);
        if (allowed)
        {
            var remove = new Button { Content = "确认删除工作树", Padding = new Thickness(12, 5, 12, 5) };
            remove.Click += (_, _) => preview.DialogResult = true;
            controls.Children.Add(remove);
        }
        body.Children.Add(controls);
        preview.Content = body;
        return preview;
    }

    private static string TreeReviewText(FlowTreeEditing.Review review) =>
        $"「{review.Tree.Display}」 · #{review.Tree.Anchor[..Math.Min(6, review.Tree.Anchor.Length)]}\n"
        + (review.Tree.Combined ? "当前被共同连通的范围：" : "将移除：")
        + $"{review.NodeLabels.Length} 个模块，{review.EdgeCount} 条连线\n"
        + string.Join("\n", review.NodeLabels.Select((label, index) => $"{index + 1}. {label}"));

    private bool CompleteTreeReview(FlowTreeEditing.Review review, bool? accepted, out string failure)
    {
        failure = "";
        return accepted == true && ConfirmTreeRemoval(review, out failure);
    }

    private bool ConfirmTreeRemoval(FlowTreeEditing.Review review, out string failure)
    {
        failure = "工作树或名称已变化，未删除。请重新预览。";
        var selected = SelectedWorkTree;
        if (selected == null || !string.Equals(selected.Id, review.Tree.Id, StringComparison.OrdinalIgnoreCase)) return false;
        if (_hasSavedFlow)
        {
            string? blocker = null;
            var members = review.Tree.NodeIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!FlowRunner.TryEditIdleFlow(_flow.Id, () =>
                {
                    var live = CurrentSavedFlow();
                    blocker = live == null || _treeSavedLiveRevision == null ? "原流程不存在或已变化。"
                        : !FlowEdits.SameOwner(_flow, live) ? "请先单独保存流程的账号归属，再重新预览删除。"
                        : FlowTreeEditing.ValidateSavedDeletion(live, _treeSavedLiveRevision, members);
                }))
                blocker = "流程仍在执行。请等完成并检查运行结果后再删除。";
            if (blocker != null) { failure = blocker; return false; }
        }
        var oldEnabledCheck = EnabledCheck.IsChecked;
        if (!FlowTreeEditing.TryApply(_flow, review, out var restore)) return false;
        var priorRemoved = _treeRemoved.ToArray();
        var removedTodayEdits = new Dictionary<string, (string Owner, bool Before, bool Want)>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in review.Tree.NodeIds)
        {
            _treeRemoved.Add(id);
            if (_todayEdits.Remove(id, out var pending)) removedTodayEdits[id] = pending;
        }
        _treeUndo = new TreeUndoState(restore!, priorRemoved, removedTodayEdits, oldEnabledCheck);
        if (_flow.Nodes.Count == 0) EnabledCheck.IsChecked = false;
        RefreshWorkTreeGraph();
        failure = "";
        return true;
    }

    private void TreeUndo_Click(object sender, RoutedEventArgs e)
    {
        if (_treeUndo is not { } undo || !FlowTreeEditing.TryUndo(_flow, undo.Restore))
        {
            TreeStatus.Text = "删树后画布又被修改，不能安全撤销。可关闭并放弃未保存修改。"; return;
        }
        _treeRemoved.Clear();
        _treeRemoved.UnionWith(undo.PreviousRemoved);
        foreach (var (id, view) in undo.RemovedTodayEdits) _todayEdits.TryAdd(id, view);
        _treeUndo = null;
        EnabledCheck.IsChecked = undo.OldEnabledCheck;
        RefreshWorkTreeGraph();
        TreeStatus.Text = "已撤销本次草稿删除。";
    }

    private void RefreshWorkTreeGraph()
    {
        _previewVersion++;
        Canvas.Load(_flow);
        RefreshTreeChoices();
        ShowPropPanel(null);
        UpdateEmptyHint();
        RefreshCondModeRow();
        RefreshValidateHint();
    }

    private bool TryPreviewNaturalTreeRemoval(string text)
    {
        var disposition = NaturalAutomationDraft.ParseDelete(text, out var intent, out var error);
        if (disposition == NaturalAutomationDraft.ParseDisposition.NoMatch) return false;
        if (disposition != NaturalAutomationDraft.ParseDisposition.Parsed || intent == null)
        {
            NaturalPreviewText.Text = error; return true;
        }
        if (intent.TargetKind != NaturalAutomationDraft.DeleteTargetKind.WorkTree)
        {
            NaturalPreviewText.Text = "整份自动化流程不会从这里删除。若要删当前画布中的工作树，请明确写「删除工作树」。";
            return true;
        }
        if (!FlowTreeEditing.TryResolveRemark(_flow, intent.TargetLabel, out var id, out error))
        {
            NaturalPreviewText.Text = error; return true;
        }
        bool allowed = FlowTreeEditing.TryReview(_flow, id!, out var preview, out error);
        if (preview == null) { NaturalPreviewText.Text = error; return true; }
        TreeTools.IsExpanded = true;
        RefreshTreeChoices(preview.Tree.Id);
        LocateTree(preview.Tree);
        NaturalPreviewText.Text = TreeReviewText(preview) + (allowed ? "\n未删除。请核对后打开确认。" : "\n" + error);
        if (allowed)
        {
            _naturalTreeReview = preview;
            NaturalOpenButton.Content = "复核并删除工作树";
            NaturalOpenButton.ToolTip = "打开精确的删除确认；取消不修改，确认仅修改当前草稿。";
            NaturalOpenButton.IsEnabled = true;
        }
        return true;
    }

    private bool OpenReviewedNaturalTree()
    {
        if (_naturalTreeReview is not { } review) return false;
        // The reviewed ID is fixed even if the user highlighted a different tree since
        // review; the modal highlights and names the original again, or rejects drift.
        InvalidateNaturalPreview();
        if (!FlowTreeEditing.CanApply(_flow, review))
            NaturalPreviewText.Text = "工作树或备注已改变，未删除。请重新生成预览。";
        else PresentTreeDeletion(review, "");
        return true;
    }
}
