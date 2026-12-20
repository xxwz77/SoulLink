using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class FlowEditorWindow
{
    private static readonly (string Title, int Before, int After)[] ReplayPresets =
    [
        ("保存最近录像 · 全部缓存", 0, 0),
        ("异常回放 · 前 20 秒 + 后 10 秒", 20, 10),
        ("完整故障现场 · 前 30 秒 + 后 60 秒", 30, 60)
    ];

    private void AddRecordingEditors(FlowNode node, FlowNodeDef definition)
    {
        int keep = Math.Clamp(_cfg.Settings.RecordKeepSeconds, 5, 600);
        bool replay = node.Type == FlowNodeType.ActSaveRecording;
        bool legacy = FlowNodeCatalog.LegacyReplay(node);
        AddParamEditor(node, definition.Params.First(p => p.Key == "user"));
        var status = RecordingHint();
        var refresh = new Button
        {
            Content = "刷新状态", Style = (Style)FindResource("GhostButton"),
            Padding = new Thickness(8, 4, 8, 4), FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right
        };
        PropPanel.Children.Add(status);
        PropPanel.Children.Add(refresh);
        int? buffered = null;
        var estimate = RecordingHint();
        void UpdateEstimate()
        {
            if (FlowNodeCatalog.RecordingIssue(node, keep) is { } issue)
            {
                estimate.Text = issue.Message;
                estimate.Foreground = UiBrush.Get("AmberBrush");
                return;
            }
            estimate.Foreground = UiBrush.Get("TextSecondary");
            if (replay)
            {
                var (requested, after) = FlowRunner.RecordingWindow(node, _cfg);
                estimate.Text = buffered is int actual
                    ? $"当前预计总时长 {Math.Min(actual, requested) + after} 秒（前 {Math.Min(actual, requested)} 秒 + 后 {after} 秒）。"
                    : $"缓存充足时预计总时长 {requested + after} 秒，实际以触发时的缓存为准。";
            }
            else if (node.Type == FlowNodeType.ActStartRecording)
            {
                int before = node.GetInt("beforeSeconds", 5);
                estimate.Text = node.Get("stopMode", "manual") == "timed"
                    ? $"预计总时长约 {Math.Min(before, buffered ?? keep) + DesktopRecording.SafetySeconds(node)} 秒（含预录）。"
                    : "实际时长取决于停止时间。预录不足时仅补入已有缓存。";
            }
        }

        ComboBox? preset = replay ? AddReplayPresets(node) : null;
        foreach (var field in definition.Params.Where(p => p.Key != "user"))
        {
            if (legacy && field.Key == "afterSeconds") continue;
            var param = legacy && field.Key == "beforeSeconds" ? new FlowParamDef
            {
                Key = "seconds", Label = "前后各几秒（旧版）", Kind = FlowParamKind.Number, Default = "10",
                Hint = $"执行时每段限制在 1 到 {keep / 2} 秒。选择任一新预设或「自定义」可分开设置。"
            } : field;
            AddParamEditor(node, param);
            if (!_fieldTargets.TryGetValue(param.Key, out var editor)) continue;
            if (editor is TextBox number && param.Kind == FlowParamKind.Number)
                number.TextChanged += (_, _) =>
                {
                    if (!legacy && preset != null && preset.SelectedIndex < ReplayPresets.Length &&
                        preset.SelectedIndex != ReplayPresetIndex(node))
                        preset.SelectedIndex = ReplayPresets.Length;
                    UpdateEstimate();
                };
            if (param.Key == "durationSeconds" && _fieldTargets["stopMode"] is ComboBox mode)
            {
                var section = PropPanel.Children[PropPanel.Children.Count - 1];
                void ShowDuration() => section.Visibility = node.Get("stopMode", "manual") == "timed"
                    ? Visibility.Visible : Visibility.Collapsed;
                ShowDuration();
                mode.SelectionChanged += (_, _) => { ShowDuration(); UpdateEstimate(); };
            }
            if (editor is CheckBox toggle)
            {
                toggle.Checked += (_, _) => { UpdateEstimate(); Canvas.Redraw(); };
                toggle.Unchecked += (_, _) => { UpdateEstimate(); Canvas.Redraw(); };
            }
        }
        if (node.Type != FlowNodeType.ActStopRecording) PropPanel.Children.Add(estimate);
        UpdateEstimate();
        AddRecordingPath(replay);
        ObserveRecordingStatus(node, status, refresh, keep, seconds => { buffered = seconds; UpdateEstimate(); });
    }

    private static int ReplayPresetIndex(FlowNode node)
    {
        if (FlowNodeCatalog.RecordingIssue(node, 600) != null) return -1;
        var window = FlowNodeCatalog.ReplayWindow(node);
        return Array.FindIndex(ReplayPresets, entry => (entry.Before, entry.After) == window);
    }

    private ComboBox AddReplayPresets(FlowNode node)
    {
        bool legacy = FlowNodeCatalog.LegacyReplay(node);
        var label = RecordingHint("回放预设");
        var combo = new ComboBox { MinHeight = 34, Margin = new Thickness(0, 4, 0, 0), FontSize = 11.5 };
        AutomationProperties.SetLabeledBy(combo, label);
        foreach (var entry in ReplayPresets) combo.Items.Add(entry.Title);
        combo.Items.Add("自定义");
        if (legacy) combo.Items.Add("沿用旧版 · 前后等长");
        int selected = ReplayPresetIndex(node);
        combo.SelectedIndex = legacy ? ReplayPresets.Length + 1 : selected < 0 ? ReplayPresets.Length : selected;
        combo.SelectionChanged += (_, _) =>
        {
            int index = combo.SelectedIndex;
            if (index < 0 || index > ReplayPresets.Length) return;
            bool custom = index == ReplayPresets.Length;
            if (custom && !legacy) return;
            int old = FlowRunner.RecordingWindow(node, _cfg).Before;
            int before = custom ? old : ReplayPresets[index].Before;
            int after = custom ? old : ReplayPresets[index].After;
            node.Set("beforeSeconds", before.ToString());
            node.Set("afterSeconds", after.ToString());
            node.Params.Remove("seconds");
            if (legacy)
            {
                MarkDirty();
                Canvas.Redraw();
                Dispatcher.InvokeAsync(() => { if (Canvas.SelectedNode == node) ShowPropPanel(node); });
            }
            else
            {
                ((TextBox)_fieldTargets["beforeSeconds"]).Text = before.ToString();
                ((TextBox)_fieldTargets["afterSeconds"]).Text = after.ToString();
            }
        };
        PropPanel.Children.Add(label);
        PropPanel.Children.Add(combo);
        return combo;
    }

    private static TextBlock RecordingHint(string text = "") => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 11,
        Foreground = UiBrush.Get("TextSecondary"), Margin = new Thickness(0, 7, 0, 0)
    };

    private void AddRecordingPath(bool replay)
    {
        var label = RecordingHint("默认保存目录（可复制）");
        var path = new TextBox
        {
            Text = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory,
                replay ? FlowNodeCatalog.RecordingFolder : FlowNodeCatalog.ContinuousRecordingFolder),
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontSize = 11.5,
            Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 4, 0, 0)
        };
        AutomationProperties.SetLabeledBy(path, label);
        PropPanel.Children.Add(label);
        PropPanel.Children.Add(path);
        PropPanel.Children.Add(RecordingHint((replay ? FlowNodeCatalog.RecordingPathTemplate :
            FlowNodeCatalog.ContinuousRecordingPathTemplate) + "\n实际目录见执行结果。封装 MP4 失败时保留原始视频流。"));
    }

    // 只在节点属性可见时查询一次。切换账号、选中其他节点或最小化后忽略旧回执。
    private void ObserveRecordingStatus(FlowNode node, TextBlock status, Button refresh, int keep, Action<int?> update)
    {
        CancellationTokenSource? pending = null;
        bool visible = false;
        async Task Query()
        {
            if (!visible || pending != null || _propertyNode != node) return;
            string setup = FlowRunner.RecordingSetupError(node, _flow.AccountId, _cfg, out var target);
            string prefix = $"缓存配置上限 {keep} 秒 · ";
            update(null);
            status.Foreground = UiBrush.Get("AmberBrush");
            if (setup.Length > 0 || target == null)
            {
                status.Text = prefix + setup;
                return;
            }
            using var request = new CancellationTokenSource();
            pending = request;
            refresh.IsEnabled = false;
            status.Text = prefix + "正在读取实际缓存…";
            status.Foreground = UiBrush.Get("TextSecondary");
            try
            {
                var snapshot = await DesktopRecording.StatusAsync(target, request.Token);
                if (request.IsCancellationRequested || !visible || _propertyNode != node) return;
                string changed = FlowRunner.RecordingSetupError(node, _flow.AccountId, _cfg, out var current);
                if (changed.Length > 0 || !ReferenceEquals(current, target))
                {
                    status.Foreground = UiBrush.Get("AmberBrush");
                    status.Text = prefix + (changed.Length > 0 ? changed : "目标已变化，请刷新状态。");
                    return;
                }
                if (!snapshot.Ok && snapshot.State != "failed")
                {
                    status.Text = prefix + "当前状态不可用。" + snapshot.Message;
                    status.Foreground = UiBrush.Get("AmberBrush");
                    return;
                }
                int seconds = snapshot.BufferEnabled ? Math.Max(0, snapshot.BufferedSeconds) : 0;
                status.Text = prefix + (snapshot.BufferEnabled ? $"当前已缓存 {seconds} 秒" : "循环缓存未启动");
                if (snapshot.BufferEnabled && snapshot.KeepSeconds != keep)
                    status.Text += $"（会话上限 {snapshot.KeepSeconds} 秒）";
                status.Text += snapshot.Active ? "\n" +
                    (snapshot.Owner == DesktopRecording.ManualOwner ? "控制台" :
                        snapshot.Owner == "flow:" + _flow.Id ? "本流程" : "其他流程") + " · " + snapshot.Name + " · " +
                    (snapshot.State switch { "stopping" => "等待停止", "finalizing" => "正在保存", _ => "录制中" })
                    : "\n当前没有持续录制";
                if (snapshot.State == "failed") status.Text += "\n上一段录像 · " + snapshot.Message;
                update(seconds);
            }
            catch (Exception) when (request.IsCancellationRequested) { }
            catch (Exception)
            {
                status.Text = prefix + "无法读取当前状态，请检查目标会话连接。";
                status.Foreground = UiBrush.Get("AmberBrush");
            }
            finally
            {
                if (pending == request) { pending = null; refresh.IsEnabled = true; }
            }
        }
        void VisibilityChanged(object? sender, EventArgs args)
        {
            bool active = status.IsLoaded && status.IsVisible && WindowState != WindowState.Minimized;
            if (active == visible) return;
            visible = active;
            if (active) _ = Query();
            else { pending?.Cancel(); pending = null; refresh.IsEnabled = true; }
        }
        status.Loaded += (_, _) => { StateChanged += VisibilityChanged; VisibilityChanged(null, EventArgs.Empty); };
        status.IsVisibleChanged += (_, _) => VisibilityChanged(null, EventArgs.Empty);
        status.Unloaded += (_, _) => { StateChanged -= VisibilityChanged; VisibilityChanged(null, EventArgs.Empty); };
        refresh.Click += async (_, _) => await Query();
    }
}
