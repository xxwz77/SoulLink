using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SoulLink.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views
{
    public partial class FlowEditorWindow : Window
    {
        private readonly AutomationFlow _flow;
        private Account _account;
        private readonly AppConfig _cfg;
        private bool _ready;
        private bool _updatingSuggestedName;
        private readonly System.Windows.Threading.DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromSeconds(1) };
        private bool _previewBusy;
        private bool _suppressTodayToggle;
        private (FlowNode Node, CheckBox Toggle, TextBlock Status)? _endTodayControls;
        private int _previewVersion;
        private static bool StandalonePlanEditor => App.IsCoopClient;

        public FlowEditorWindow(AutomationFlow flow, Account account, AppConfig cfg,
                                bool isNew = false)
        {
            InitializeComponent();
            _flow = FlowEdits.DraftOf(flow);
            _account = account;
            _cfg = cfg;
            _flow.AutoName = FlowName.UsesSuggestion(_flow, account);
            if (_flow.AutoName == true) _flow.Name = FlowName.Suggest(_flow, cfg);
            BeginFlowDraft(flow, isNew);

            HeaderText.Text = "自动化流程";
            foreach (var owner in cfg.Accounts.Where(a => a != null && !string.IsNullOrWhiteSpace(a.Id)).DistinctBy(a => a.Id))
            {
                var label = owner.Caption == owner.UserName ? owner.UserName : $"{owner.Caption} · {owner.UserName}";
                OwnerPicker.Items.Add(new ComboBoxItem { Content = label, Tag = owner, IsSelected = owner.Id == account.Id });
            }
            RefreshDailyState();
            NameBox.Text = _flow.Name;
            EnabledCheck.IsChecked = IsCoopSchedule ? flow.Enabled && !flow.Paused : _flow.Enabled;
            if (IsCoopSchedule)
            {
                OwnerPicker.IsEnabled = false;
                ConfigStore.ConfigurationChanged += OnCoopScheduleConfigChanged;
                Closed += (_, _) => ConfigStore.ConfigurationChanged -= OnCoopScheduleConfigChanged;
            }
            if (_flow.MigrationNotes.Count > 0) OnCanvasNotice(string.Join("；", _flow.MigrationNotes));

            if (StandalonePlanEditor)
            {
                HeaderText.Text = "大号排程自动化";
                LibraryArea.Visibility = PaintModeToggle.Visibility = WorkTreeButton.Visibility =
                    RunNowButton.Visibility = DeleteFlowButton.Visibility = Visibility.Collapsed;
                LibraryColumn.Width = LibraryGap.Width = new GridLength(0);
                Canvas.StructureLocked = true;
            }
            else
            {
                BuildLibrary();
                BuildHelp();
            }

            Canvas.NodeSelected += OnNodeSelected;
            Canvas.Changed += () =>
            {
                RefreshTreeChoices();
                _previewVersion++;
                RefreshCondModeRow();
                RefreshValidateHint();
                _ = RefreshConditionPreview();
            };
            Canvas.NodeDeleteRequested += OnNodeDelete;
            BgiDataCenter.AccountDataChanged += OnSharedBgiDataChanged;
            Closed += (_, __) => BgiDataCenter.AccountDataChanged -= OnSharedBgiDataChanged;
            DesktopPlugins.Changed += OnDesktopModulesChanged;
            Closed += (_, __) => DesktopPlugins.Changed -= OnDesktopModulesChanged;
            Canvas.Notice += OnCanvasNotice;
            Canvas.PaintStatusChanged += PaintStatus_Changed;
            FlowRunner.Scanned += OnFlowScanned;
            Closed += (_, __) => FlowRunner.Scanned -= OnFlowScanned;
            _previewTimer.Tick += async (_, __) => await RefreshConditionPreview();
            Loaded += async (_, __) => { _previewTimer.Start(); await RefreshConditionPreview(); };
            Unloaded += (_, __) => _previewTimer.Stop();
            Closed += (_, __) => _previewTimer.Stop();
            Closed += (_, __) => EndGuide();

            RefreshCondModeRow();

            _ready = true;

            // ★ 2026-11-26 用户要求：新建自动化**不再默认塞入「定时·间隔」触点**。
            //   由用户在画布上自行添加需要的条件 / 触发器，空画布保持空白。

            Canvas.Load(_flow);
            RefreshTreeChoices();
            UpdateEmptyHint();

            // 首次打开时播放引导；用户可勾选“不再弹出”，之后仍可从使用说明重播。
            if (!StandalonePlanEditor) Loaded += (_, __) => ShowFlowGuide(force: false);

        }

        /// <summary>
        /// 连线操作反馈。
        /// ★ 用户要求"改完要说清楚发生了什么"：连线被顶替、被拒绝都要看得见，
        ///   否则用户盯着一条没反应的线，会以为是画布坏了。
        /// </summary>
        private string _operationNotice = "";
        /// <summary>画笔状态显示在画布浮层，不占用底部校验提示行。</summary>
        private void PaintStatus_Changed(string text)
        {
            if (PaintBar == null) return;
            PaintBar.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
            if (PaintBarText != null) PaintBarText.Text = text ?? "";
        }
        private void OnCanvasNotice(string text)
        {
            _operationNotice = text ?? "";
            ShowHintText();
            _noticeTimer?.Stop();
            _noticeTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            _noticeTimer.Tick -= NoticeTick;
            _noticeTimer.Tick += NoticeTick;
            _noticeTimer.Start();
        }
        private System.Windows.Threading.DispatcherTimer? _noticeTimer;
        private void NoticeTick(object? sender, EventArgs e)
        {
            _noticeTimer?.Stop(); _operationNotice = ""; RefreshValidateHint();
        }
        private void ShowHintText()
        {
            if (ValidateHint == null) return;
            var view = ValidateHint.Content as TextBlock ?? new TextBlock();
            ValidateHint.Content = view;
            if (_operationNotice.Length == 0) return;
            ValidateHint.Visibility = Visibility.Visible;
            view.Text = _operationNotice;
            ValidateHint.Foreground = UiBrush.Get("DesktopAccent");
            ValidateHint.ToolTip = _operationNotice;
        }

        /// <summary>条件聚合方式那一行：只有在有 ≥2 个条件时才显示。</summary>
        private void RefreshCondModeRow() { } // 每个条件自行选择全部满足或任一满足。

        private void UpdateEmptyHint()
        {
            EmptyHint.Visibility = _flow.Nodes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            RefreshValidateHint();
        }

        private FlowValidator.Issue? _hintIssue;
        private Button? _bgiPickerButton;
        private readonly Dictionary<string, FrameworkElement> _fieldTargets = new(StringComparer.OrdinalIgnoreCase);
        private FrameworkElement? _highlightedField;
        private readonly Brush _normalFieldBorder = UiBrush.Get("TextPrimary", 0x30);
        private static readonly Brush ErrorFieldBorder = UiBrush.Get("RoseBrush");

        private void RefreshValidateHint()
        {
            if (ValidateHint == null) return;
            if (_ready && _flow.AutoName == true)
            {
                string suggestion = FlowName.Suggest(_flow, _cfg);
                if (NameBox.Text != suggestion)
                {
                    _updatingSuggestedName = true;
                    try { _flow.Name = suggestion; NameBox.Text = suggestion; }
                    finally { _updatingSuggestedName = false; }
                }
            }
            try
            {
                var report = ValidateDraft();
                var text = ValidateHint.Content as TextBlock ?? new TextBlock();
                ValidateHint.Content = text;
                text.TextWrapping = TextWrapping.Wrap;
                if (_flow.Nodes.Count == 0) { ValidateHint.Visibility = Visibility.Collapsed; _hintIssue = null; return; }
                if (_operationNotice.Length > 0) { ShowHintText(); return; }
                ValidateHint.Visibility = Visibility.Visible;
                var issue = report.Issues.FirstOrDefault(i => i.IsError) ?? report.Issues.FirstOrDefault();
                _hintIssue = issue;
                // 左下角同时给出“能否运行”和“今天会不会跑”两个结论。
                var today = _flow.TodayRunState();
                string todayTip = "\n今日：" + today.Text;
                if (report.HasError)
                {
                    text.Text = "✕ " + (issue?.Message ?? "流程不能运行") + "（点击前往）" + todayTip;
                    ValidateHint.Foreground = UiBrush.Get("RoseBrush");
                    ValidateHint.Cursor = issue?.Node != null ? Cursors.Hand : Cursors.Arrow;
                    ValidateHint.ToolTip = report.ToText() + "\n\n点击定位到相关模块" + todayTip;
                }
                else if (issue != null)
                {
                    text.Text = "提醒：" + issue.Message + "（点击前往）" + todayTip;
                    ValidateHint.Foreground = UiBrush.Get("AmberBrush");
                    ValidateHint.Cursor = issue.Node != null ? Cursors.Hand : Cursors.Arrow;
                    ValidateHint.ToolTip = report.ToText() + todayTip;
                }
                else
                {
                    text.Text = "✔ 可以运行" + todayTip;
                    ValidateHint.Foreground = today.WillRun
                        ? UiBrush.Get("MintBrush") : UiBrush.Get("AmberBrush");
                    ValidateHint.Cursor = Cursors.Arrow; ValidateHint.ToolTip = today.Text;
                }
            }
            catch { }
        }

        private void ValidateHint_Click(object sender, RoutedEventArgs e)
        {
            if (_operationNotice.Length > 0) { _operationNotice = ""; _noticeTimer?.Stop(); RefreshValidateHint(); return; }
            if (_hintIssue?.Node != null)
            {
                Canvas.Select(_hintIssue.Node);
                HighlightIssue(_hintIssue);
            }
        }
        private void HighlightIssue(FlowValidator.Issue issue)
        {
            var target = _fieldTargets.TryGetValue(issue.ParamKey, out var field) ? field : null;
            if (issue.Target == "bgi") target = _bgiPickerButton;
            if (target == null) return;
            _highlightedField = target;
            if (target is Control control) { control.BorderBrush = ErrorFieldBorder; control.BorderThickness = new Thickness(2); }
            target.BringIntoView(); target.Focus();
        }
        private void ClearFieldHighlights()
        {
            if (_highlightedField != null)
            { if (_highlightedField is Control control) { control.BorderBrush = _normalFieldBorder; control.BorderThickness = new Thickness(1); } }
            _highlightedField = null;
        }
        private void RegisterField(string key, FrameworkElement target)
        {
            _fieldTargets[key] = target;
            target.Tag = key;
        }
        private void RefreshFieldHighlight()
        {
            ClearFieldHighlights();
            if (_hintIssue != null && Canvas.SelectedNode == _hintIssue.Node) HighlightIssue(_hintIssue);
        }
        // ── 首次使用引导：半透明遮罩 + 分步高亮 + 自绘示例（不依赖真实状态） ──
        //
        //   ★ 设计要点（按反馈修正）：
        //     1. 遮罩盖住整个操作区，只挖空当前要讲解的区域，视线自然被引过去；
        //     2. 示例节点/状态灯由本层自己画“假数据”，不受真实流程与预览影响，
        //        演什么就一定是什么；
        //     3. 不再有弹窗：说明文字与按钮直接放在遮罩层里，按钮固定在右下角。

        private FlowGuideOverlay? _guide;
        private bool _guideShown;

        /// <summary>只显示操作演示，不创建节点、不执行动作、不修改配置。</summary>
        private void ShowFlowGuide(bool force)
        {
            try
            {
                if (_guide != null) return;
                if (!force && (_guideShown || !_showFlowGuide)) return;
                _guideShown = true;
                CloseLibraryMenu();
                GuideLayer.Children.Clear();
                GuideLayer.Visibility = Visibility.Visible;
                _guide = new FlowGuideOverlay(
                    FlowGuideOverlay.BuildSteps(LibPanel, CanvasScroll, PropPanel, ValidateHint),
                    EndGuide,
                    () => !_showFlowGuide,
                    checkedValue => _showFlowGuide = !checkedValue);
                _guide.SetSceneReferences(CanvasScroll, PropPanel);
                GuideLayer.Children.Add(_guide);
                GuideLayer.SizeChanged += (_, _) => _guide?.SyncHostSize();
                _guide.SyncHostSize();
                _guide.Start();
            }
            catch (Exception ex)
            {
                EndGuide();
                ThemedMessage.Info(this, "引导", "引导没能显示：" + ex.Message);
            }
        }

        private void EndGuide()
        {
            try
            {
                _guide?.Close();
                _guide = null;
                GuideLayer.Children.Clear();
                GuideLayer.Visibility = Visibility.Collapsed;
                ValidateHint.IsHitTestVisible = true;
                RefreshValidateHint();
                _ = RefreshConditionPreview();
            }
            catch { }
        }

        private void CloseGuide() => EndGuide();


        private void BuildHelp()
        {
            HelpPanel.Children.Clear();

            void Add(string title, string desc)
            {
                HelpPanel.Children.Add(new TextBlock
                {
                    Text = title,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = UiBrush.Get("TextPrimary"),
                    Margin = new Thickness(0, 10, 0, 3),
                    TextWrapping = TextWrapping.Wrap
                });
                HelpPanel.Children.Add(new TextBlock
                {
                    Text = desc,
                    FontSize = 10,
                    Foreground = UiBrush.Get("TextMuted"),
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 16
                });
            }

            Add("① 从哪里开始",
                "左侧单击或拖放模块。互不连线的流程可以放在同一画布上。用 Alt + 滚轮缩放，按住空白处拖动，点击「自动排列」整理节点。");
            Add("② 正确连线",
                "从下方出口拖到目标。点击起点再点目标仅用于「画笔模式」；Esc 或再次点击开关退出。");
            Add("③ 状态灯不是执行结果",
                "绿色＝此刻满足，灰色＝不满足，琥珀＝数据不可用。约每秒只读预览；不执行动作，也不表示已运行。");
            Add("④ 条件怎样组合",
                "有上游的条件可选「全部满足」或「任一满足」；取反只改变本条件。动作和结束的入线没有全部/任一选项。");
            Add("⑤ 支路与动作",
                "普通扇出选择全部支路，但动作依次执行，并非同时。「选择分支」只走第一条满足的支路。");
            Add("⑥ 信号保留到本轮结束",
                "条件导通后保留到所在流程走完。串联的第一个动作完成后，后续模块仍可继续。");
            Add("⑦ 启动不等于任务完成",
                "启动 BGI / 一条龙 / 配置组成功，仅表示请求被接受。继续接「配置组状态」或日志条件，确认真实完成。");
            Add("⑧ 等待与失败",
                "已触发的等待按设定时间计时。动作失败后可查看执行结果，再核对条件和目标。");
            Add("⑨ 每天完成与日界",
                "实际走到「当天完成」后，所在流程停止当天触发。同一画布上的其他独立流程仍运行。到了所选日界，该流程可再次触发。");
            Add("⑩ 没有每天完成",
                "一轮完成后清除本轮状态，条件重新满足即可再次执行，不设置日界。");
            Add("⑪ 今天运行这个流程",
                "在「每天完成」属性中设置：勾选恢复本业务日，取消则今日不运行；保存后生效。恢复后的当轮不保证只再跑一次。");
            Add("⑫ 自检与立即运行",
                "自检定位结构问题，不试运行。立即运行会执行真实动作，但仍需条件导通，并受启用、暂停和今日状态限制。");
            var replay = new Button
            {
                Content = "▶ 重新播放引导动画",
                Style = (Style)FindResource("GhostButton"),
                Margin = new Thickness(0, 14, 0, 4),
                Padding = new Thickness(10, 6, 10, 6),
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            replay.Click += (_, __) => ShowFlowGuide(force: true);
            HelpPanel.Children.Add(replay);
        }

        // ── 从模块库拖拽节点到画布 ──────────────────────────────

        private FlowNodeDef? _draggingDef;
        private Border? _dragGhost;

        /// <summary>开始从模块库拖拽：在画布上显示一个半透明预览块。</summary>
        private void BeginDragFromLibrary(FlowNodeDef def)
        {
            try
            {
                _draggingDef = def;
                CloseLibraryMenu();

                if (_dragGhost == null)
                {
                    _dragGhost = new Border
                    {
                        Width = FlowCanvas.NodeW,
                        Height = FlowCanvas.NodeH,
                        CornerRadius = new CornerRadius(12),
                        BorderThickness = new Thickness(2),
                        BorderBrush = UiBrush.Get("DesktopAccent", 0xCC),
                        Background = UiBrush.Get("DialogSurface", 0xCC),
                        IsHitTestVisible = false,
                        Child = new TextBlock
                        {
                            Text = def.Title,
                            FontSize = 12.5,
                            Foreground = UiBrush.Get("TextPrimary"),
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    };
                    Canvas.Children.Add(_dragGhost);
                }

                Canvas.CaptureMouse();
                Canvas.MouseMove += Canvas_DragMove;
                Canvas.MouseLeftButtonUp += Canvas_DragUp;
            }
            catch { }
        }

        private void Canvas_DragMove(object sender, MouseEventArgs e)
        {
            if (_dragGhost == null) return;
            try
            {
                var p = e.GetPosition(Canvas);
                System.Windows.Controls.Canvas.SetLeft(_dragGhost, Math.Max(0, p.X - FlowCanvas.NodeW / 2));
                System.Windows.Controls.Canvas.SetTop(_dragGhost, Math.Max(0, p.Y - FlowCanvas.NodeH / 2));
            }
            catch { }
        }

        private void Canvas_DragUp(object sender, MouseButtonEventArgs e)
        {
            try
            {
                Canvas.MouseMove -= Canvas_DragMove;
                Canvas.MouseLeftButtonUp -= Canvas_DragUp;
                Canvas.ReleaseMouseCapture();

                if (_dragGhost != null)
                {
                    Canvas.Children.Remove(_dragGhost);
                    _dragGhost = null;
                }

                var def = _draggingDef;
                _draggingDef = null;
                if (def == null) return;

                var p = e.GetPosition(Canvas);
                AddNode(def, new Point(p.X - FlowCanvas.NodeW / 2, p.Y - FlowCanvas.NodeH / 2));
            }
            catch { }
        }

        /// <summary>点模块库里的项 → 在画布上添加一个节点。</summary>
        private void AddNode(FlowNodeDef def, Point? at = null)
        {
            try
            {
                // ★ 不再限制"只能有一个触发器"：
                //   多个没有上游连线的判定节点都是入口，任一命中即可触发流程。
                //   触发器与条件已经合并，用户拖几次都合理。

                var node = new FlowNode
                {
                    Kind = def.Kind,
                    X = 40,
                    Y = 40
                };

                // 默认参数
                def.Apply(node);

                // 位置：拖动落点优先；没有落点（单击）时错开摆放
                if (at.HasValue)
                {
                    node.X = Math.Max(0, at.Value.X);
                    node.Y = Math.Max(0, at.Value.Y);
                }
                else
                {
                    // 找一个没被任何已有节点占用的空格，避免新节点叠在一起看不见。
                    double gapX = 24, gapY = 30, stepX = 260, stepY = 110;
                    for (int row = 0; row < 40; row++)
                    {
                        for (int col = 0; col < 8; col++)
                        {
                            double x = 40 + col * stepX, y = 40 + row * stepY;
                            bool free = !_flow.Nodes.Any(n =>
                                Math.Abs(n.X - x) < stepX - gapX && Math.Abs(n.Y - y) < stepY - gapY);
                            if (!free) continue;
                            node.X = x; node.Y = y; row = 40; break;
                        }
                    }
                }

                _flow.Nodes.Add(node);
                Canvas.Load(_flow);
                // Single-click insertion may need to reveal the node. A mouse drop
                // is already positioned in the current viewport.
                if (at == null)
                {
                    Canvas.UpdateLayout();
                    Canvas.BringIntoView(new Rect(node.X, node.Y, FlowCanvas.NodeW, FlowCanvas.NodeH));
                }
                Canvas.Select(node);
                UpdateEmptyHint();
                RefreshCondModeRow();
            }
            catch (Exception ex)
            {
                ThemedMessage.Info(this, "提示", "添加节点失败：" + ex.Message);
            }
        }

        private void OnNodeDelete(FlowNode node)
        {
            if (StandalonePlanEditor) return;
            try
            {
                if (node.Kind == FlowNodeKind.Trigger)
                {
                    if (!ThemedMessage.Confirm(this, "删除触发器", "确定删除此触发器及其连线吗？")) return;
                }

                var beforeTrees = FlowTreeEditing.Read(_flow);
                _flow.Nodes.RemoveAll(n => n.Id == node.Id);
                _flow.Edges.RemoveAll(e => e.From == node.Id || e.To == node.Id);
                FlowTreeEditing.AfterSingleNodeRemoved(_flow, beforeTrees, node.Id);
                _todayEdits.Remove(node.Id);
                _previewVersion++;
                Canvas.Load(_flow);
                RefreshTreeChoices();
                ShowPropPanel(null);
                UpdateEmptyHint();
                RefreshCondModeRow();
                RefreshValidateHint();
                _ = RefreshConditionPreview();
            }
            catch { }
        }

        private void ClearPropPanel()
        {
            _propUi.Clear();
        }

        /// <summary>当前属性面板上动态创建的控件（切换节点时要清掉事件）。</summary>
        private readonly List<object> _propUi = new List<object>();

        // ══════════ 右侧属性面板 ══════════

        private FlowNode? _propertyNode;

        private void OnNodeSelected(FlowNode? node)
        {
            ShowPropPanel(node);
            if (node != null) PickWorkTreeFromNode(node);
        }

        private void ShowPropPanel(FlowNode? node)
        {
            if (_propertyNode != node)
            {
                _propertyNode = node;
                PropScroll.ScrollToTop();
            }
            _scheduleProgress = null;
            _endTodayControls = null;
            _bgiPickerButton = null;
            PropPanel.Children.Clear();
            ClearPropPanel();
            _fieldTargets.Clear(); ClearFieldHighlights();

            if (node == null)
            {
                PropPanel.Children.Add(new TextBlock
                {
                    Text = "选中画布中的节点以编辑属性。",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = UiBrush.Get("TextSecondary")
                });
                return;
            }

            var kind = node.IsContact ? FlowNodeKind.Condition : node.Kind;
            var definitions = StandalonePlanEditor ? FlowNodeCatalog.ByKind(kind) : EditorDefinitions(kind);
            var activeDefinition = StandalonePlanEditor ? definitions.FirstOrDefault(item => item.Matches(node))
                : FlowModuleActions.EditorDefinition(node, definitions);
            var def = activeDefinition ?? FlowNodeCatalog.Get(node.Type);

            var typeCombo = new ComboBox
            {
                MinHeight = 34,
                Padding = new Thickness(10, 0, 9, 0),
                FontWeight = FontWeights.SemiBold,
                ToolTip = def?.Desc
            };
            System.Windows.Automation.AutomationProperties.SetName(typeCombo, "节点类型");

            // 原触发器和条件已统一成触点，可在同一池里切换数据源。
            bool changeTaskKind = StandalonePlanEditor && CoopMainOnlinePlan.IsTask(node) && node.Id != CoopMainOnlinePlan.Solo;
            typeCombo.IsEnabled = !StandalonePlanEditor || changeTaskKind;
            foreach (var cand in definitions)
            {
                if (StandalonePlanEditor
                    ? cand.Type == node.Type || changeTaskKind && cand.Type is FlowNodeType.ActStartGroups or FlowNodeType.ActStartOneDragon
                    : cand.Type != FlowNodeType.ActSendQqScreenshot || node.Type == cand.Type || DesktopPlugins.IsModuleRunning("qq-bot"))
                {
                    var item = new ComboBoxItem { Content = cand.Title, Tag = cand };
                    typeCombo.Items.Add(item);
                    if (cand == activeDefinition) typeCombo.SelectedItem = item;
                }
            }

            if (typeCombo.SelectedItem == null)
            {
                var current = new ComboBoxItem { Content = node.Title };
                typeCombo.Items.Insert(0, current);
                typeCombo.SelectedItem = current;
            }

            typeCombo.SelectionChanged += (_, __) =>
            {
                if (typeCombo.SelectedItem is not ComboBoxItem { Tag: FlowNodeDef next } || next == activeDefinition || next.Matches(node)) return;

                if (StandalonePlanEditor)
                {
                    node.Type = next.Type;
                    node.Params = new() { [FlowNodeCatalog.LaunchModeKey] = FlowNodeCatalog.LaunchModeChildProcess };
                    MarkDirty();
                    Canvas.Redraw();
                    Dispatcher.InvokeAsync(() => ShowPropPanel(node));
                    return;
                }

                // 切换类型：保留位置、连线、以及「目标用户」
                // ★ 原来直接清空 Params，把 user 也丢了，
                //   导致"选了 A2 但取不到 A2 的 BGI 路径"（用户实测）。
                string keepUser = node.Get("user");

                next.Apply(node);

                // 把目标用户还回去
                if (keepUser.Length > 0) node.Set("user", keepUser);

                MarkDirty();
                Canvas.Redraw();

                // 重建属性面板（参数列表变了）
                Dispatcher.InvokeAsync(() => ShowPropPanel(node));
            };

            PropPanel.Children.Add(typeCombo);
            _propUi.Add(typeCombo);

            if (node.Type == FlowNodeType.ActModuleAction && activeDefinition == null)
                PropPanel.Children.Add(new TextBlock
                {
                    Text = "当前动作不可用，请在模块仓库检查相应模块与功能开关。",
                    TextWrapping = TextWrapping.Wrap, Foreground = UiBrush.Get("TextSecondary"),
                    Margin = new Thickness(0, 8, 0, 0)
                });

            // 参数
            if (def != null && !StandalonePlanEditor && FlowNodeCatalog.IsRecording(node.Type))
                AddRecordingEditors(node, def);
            else if (def != null)
            {
                foreach (var p in def.Params.Where(p => p.Key != FlowNodeCatalog.BgiQueueResumeKey
                        && (!StandalonePlanEditor || IsStandalonePlanParameter(node, p.Key))
                        && ShouldShowScheduleParameter(node, p.Key))
                    .OrderBy(p => p.Key == "user" ? 0 : p.Kind == FlowParamKind.BgiQueueMode ? 1 : 2))
                    AddParamEditor(node, p);
                if (node.Type == FlowNodeType.ActShell) UpdateShellFields(node);
                if (activeDefinition?.ModuleChoiceLabel is { } label)
                    AddModuleSelector(node, label);
            }

            // ★ BGI 相关节点：显示将使用的 BGI 路径，让用户能确认/修改
            if (!StandalonePlanEditor && UsesBgi(node.Type))
                AddBgiPathEditor(node);

            // ★ 日界只属于 END 节点；无 END 的流程是循环执行。
            if (node.Kind == FlowNodeKind.Terminate)
                AddEndEditors(node);

            if (node.Type == FlowNodeType.TrigSchedule)
                AddScheduleProgressHint(node);

            if (StandalonePlanEditor) return;

            if (node.IsContact)
            {
                var combination = new StackPanel();
                combination.Children.Add(new TextBlock
                {
                    Text = "条件组合", FontSize = 12, FontWeight = FontWeights.SemiBold,
                    Foreground = UiBrush.Get("TextPrimary")
                });
                var op = new ComboBox { Margin = new Thickness(0, 5, 0, 0), MinHeight = 32 };
                System.Windows.Automation.AutomationProperties.SetName(op, "条件组合方式");
                op.Items.Add(new ComboBoxItem { Content = "全部满足才继续", Tag = "AND" });
                op.Items.Add(new ComboBoxItem { Content = "任一满足就继续", Tag = "OR" });
                foreach (ComboBoxItem item in op.Items) if ((string)item.Tag == (node.Logic == FlowLogicOp.OR ? "OR" : "AND")) item.IsSelected = true;
                op.SelectionChanged += (_,__) => { node.Logic = op.SelectedIndex == 1 ? FlowLogicOp.OR : FlowLogicOp.AND; MarkDirty(); Canvas.Redraw(); };
                combination.Children.Add(op);
                var neg = new CheckBox { Content = "条件不满足时继续", IsChecked = node.Negated, Style = (Style)FindResource("GlassCheckBox"), Margin = new Thickness(0,8,0,0) };
                neg.Checked += (_,__) => { node.Negated = true; MarkDirty(); Canvas.Redraw(); };
                neg.Unchecked += (_,__) => { node.Negated = false; MarkDirty(); Canvas.Redraw(); };
                combination.Children.Add(neg);
                PropPanel.Children.Add(new Border
                {
                    BorderBrush = UiBrush.Get("StrokeSoft"), BorderThickness = new Thickness(0, 1, 0, 0),
                    Margin = new Thickness(0, 14, 0, 0), Padding = new Thickness(0, 10, 0, 0), Child = combination
                });
            }

            // 删除按钮
            var del = new Button
            {
                Content = "删除节点",
                Style = (Style)FindResource("GhostButton"),
                Padding = new Thickness(12, 7, 12, 7),
                Margin = new Thickness(0, 16, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                FontSize = 11.5
            };
            del.Click += (_, __) => OnNodeDelete(node);
            PropPanel.Children.Add(del);
        }

        private static bool IsStandalonePlanParameter(FlowNode node, string key) => node.Type switch
        {
            FlowNodeType.TrigSchedule => key is "time" or "stepSeconds" or "resetAfter",
            FlowNodeType.CondCoopLogAfterBulk => key == "pattern",
            FlowNodeType.ActStartGroups => key == "groups",
            FlowNodeType.ActStartOneDragon => key == "name",
            _ => false,
        };

        private void UpdateShellFields(FlowNode node)
        {
            bool file = node.Get("shellMode") == "file";
            foreach (var key in new[] { "command", "path" })
                if (_fieldTargets.TryGetValue(key, out var field) && FindAncestor<StackPanel>(field) is { } block)
                    block.Visibility = (key == "path") == file ? Visibility.Visible : Visibility.Collapsed;
        }

        private void AddParamEditor(FlowNode node, FlowParamDef p)
        {
            var block = new StackPanel { Margin = new Thickness(0, 9, 0, 0) };

            var label = new TextBlock
            {
                Text = p.Label,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = UiBrush.Get("TextPrimary"),
                TextWrapping = TextWrapping.Wrap
            };
            if (p.Kind is not (FlowParamKind.Bool or FlowParamKind.BgiQueueMode)) block.Children.Add(label);

            switch (p.Kind)
            {
                case FlowParamKind.WeekDays:
                    block.Children.Add(BuildWeekDaysEditor(node, p.Key));
                    break;
                case FlowParamKind.NotificationChannels:
                    block.Children.Add(BuildNotificationChannelsEditor(node, p.Key));
                    break;
                case FlowParamKind.Bool:
                {
                    var cb = new CheckBox
                    {
                        Content = label,
                        IsChecked = node.GetBool(p.Key, p.Default == "true"),
                        Style = (Style)FindResource("GlassCheckBox"),
                        Margin = new Thickness(0, 3, 0, 0),
                        FontSize = 11.5
                    };
                    cb.Checked += (_, __) => { node.Set(p.Key, "true"); MarkDirty(); };
                    cb.Unchecked += (_, __) => { node.Set(p.Key, "false"); MarkDirty(); };
                    if (node.Type == FlowNodeType.ActSendThirdPartyNotification) RegisterField(p.Key, cb);
                    block.Children.Add(cb);
                    _propUi.Add(cb);
                    break;
                }

                case FlowParamKind.BgiQueueMode:
                {
                    var toggle = new CheckBox
                    {
                        Content = label,
                        IsChecked = FlowNodeCatalog.IsBgiAssistantEnabled(node.Get(p.Key, p.Default)),
                        Style = (Style)FindResource("GlassCheckBox"),
                        Margin = new Thickness(0, 3, 0, 0)
                    };
                    void SaveMode()
                    {
                        node.Set(p.Key, toggle.IsChecked == true ? FlowNodeCatalog.BgiQueuePreempt : FlowNodeCatalog.BgiQueueOff);
                        node.Params.Remove(FlowNodeCatalog.BgiQueueResumeKey);
                        UpdateProgramLaunchModeEditor(node);
                        MarkDirty();
                        Canvas.Redraw();
                    }
                    toggle.Checked += (_, __) => SaveMode();
                    toggle.Unchecked += (_, __) => SaveMode();
                    RegisterField(p.Key, toggle);
                    block.Children.Add(toggle);
                    block.Children.Add(new TextBlock
                    {
                        Text = p.Hint, FontSize = 10.5, Foreground = UiBrush.Get("TextMuted"),
                        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 4, 0, 0)
                    });
                    _propUi.Add(toggle);
                    break;
                }

                case FlowParamKind.KeyCapture:
                {
                    // ★★ 2.17.34：按键**捕获**，不是文本输入 ★★
                    //
                    //   用户原话："按键录入不应该是文本框，用户按什么键就是什么键，
                    //   也可以组合键录入，这样才对。"
                    //
                    //   做法：一个只读样式的框（显示已录的按键），点它进入"监听"状态，
                    //   期间吞掉按键事件、把按下的修饰键 + 主键拼成 "CTRL+A" / "F12"，
                    //   抬起主键后结束并写回节点参数。Esc 取消，Backspace 清空。
                    // ★★ 2.17.35：改用 **TextBox** 而不是 Border ★★
                    //
                    //   用户实测："光标放上去会变手指，点击无反应，无法录入"。
                    //   根因：Border 是 Decorator，不是 Control —— 虽然设了
                    //   Focusable=true，`Focus()` 往往拿不到**键盘焦点**，
                    //   于是 PreviewKeyDown 根本不会触发（光标变了、点击也进来了，
                    //   但按键全被别的元素吃掉）。
                    //
                    //   TextBox 天生可聚焦、可收键盘输入，用它当"录入框"最稳。
                    //   设为只读 + 隐藏插入符，让它看起来像普通显示框；
                    //   真正的按键处理走 PreviewKeyDown（在只读 TextBox 上照样触发）。
                    var keyBox = new TextBox
                    {
                        MinHeight = 34,
                        Margin = new Thickness(0, 6, 0, 0),
                        Style = (Style)FindResource("InlineTextBox"),
                        // ★ 不用 IsReadOnly：只读 TextBox 在部分场景下不参与点击聚焦
                        //   （表现为"光标是手、点了没反应"）。改为可编辑但**拦截所有输入**：
                        //   PreviewTextInput / PreviewKeyDown 里一律 Handled，
                        //   所以用户永远改不了文字，但焦点与按键事件都能正常到达。
                        IsReadOnly = false,
                        Cursor = Cursors.IBeam,
                        FontSize = 12,
                        TextAlignment = TextAlignment.Left,
                        VerticalContentAlignment = VerticalAlignment.Center,
                        Text = "",
                        ToolTip = "点一下，然后直接按下要发送的按键；可单按 CTRL/SHIFT/ALT，也可组合键"
                    };
                    // 用 TextBox 的文字来显示状态，颜色靠 Foreground 区分。
                    // （原来用 Border+TextBlock，改 TextBox 后这两个 helper 也跟着改。）

                    bool listening = false;
                    var pressedMods = new List<Key>();

                    void Render()
                    {
                        string cur = node.Get(p.Key, p.Default);
                        if (listening)
                        {
                            keyBox.Text = "请按下要发送的按键…（可单按 CTRL/SHIFT/ALT，或按「取消」退出）";
                            keyBox.Foreground = UiBrush.Get("DesktopAccent");
                            keyBox.BorderBrush = UiBrush.Get("DesktopAccent");
                        }
                        else if (string.IsNullOrEmpty(cur))
                        {
                            keyBox.Text = "点击这里，然后按下按键（可组合键）";
                            keyBox.Foreground = UiBrush.Get("TextSecondary");
                            keyBox.BorderBrush = UiBrush.Get("TextPrimary", 0x40);
                        }
                        else
                        {
                            keyBox.Text = cur;
                            keyBox.Foreground = UiBrush.Get("TextPrimary");
                            keyBox.BorderBrush = UiBrush.Get("MintBrush", 0x50);
                        }
                        // 只读框不能被编辑；把插入符藏到末尾也不显示
                        keyBox.CaretIndex = keyBox.Text?.Length ?? 0;
                    }

                    string ModName(Key k) => k switch
                    {
                        Key.LeftCtrl or Key.RightCtrl => "CTRL",
                        Key.LeftAlt or Key.RightAlt => "ALT",
                        Key.LeftShift or Key.RightShift => "SHIFT",
                        Key.LWin or Key.RWin => "WIN",
                        _ => ""
                    };

                    void StopListen()
                    {
                        listening = false;
                        pressedMods.Clear();
                        Render();
                    }

                    void StartListen()
                    {
                        listening = true;
                        pressedMods.Clear();
                        // TextBox 必须先把键盘焦点真正拿过来，PreviewKeyDown 才会触发。
                        keyBox.Focus();
                        Keyboard.Focus(keyBox);
                        Render();
                    }

                    // 用 PreviewMouseLeftButtonDown：TextBox 内部可能把普通
                    // MouseLeftButtonDown 标记为已处理（用于定位插入符），冒到这里就没了。
                    keyBox.PreviewMouseLeftButtonDown += (_, ev) =>
                    {
                        StartListen();
                        ev.Handled = true;   // 别让 TextBox 自己处理（会尝试进入编辑态）
                    };
                    keyBox.GotKeyboardFocus += (_, __) => { if (!listening) StartListen(); };
                    keyBox.LostKeyboardFocus += (_, __) => { if (listening) StopListen(); };

                    // 拦掉一切"打字"来源，保证框里的内容只能由捕获逻辑写入
                    keyBox.PreviewTextInput += (_, ev) => { ev.Handled = true; };
                    // CommandManager 上挂：粘贴/剪切也不能污染捕获框
                    keyBox.AddHandler(System.Windows.Input.CommandManager.PreviewExecutedEvent,
                        new System.Windows.Input.ExecutedRoutedEventHandler((_, ev) =>
                        {
                            if (ev.Command == System.Windows.Input.ApplicationCommands.Paste
                                || ev.Command == System.Windows.Input.ApplicationCommands.Cut)
                                ev.Handled = true;
                        }));
                    // 本次监听里是否已经按过"主键"（决定修饰键松开时怎么处理）
                    bool sawMainKey = false;
                    DateTime lastModDownAt = DateTime.MinValue;

                    keyBox.PreviewKeyDown += (_, ev) =>
                    {
                        if (!listening) { ev.Handled = true; return; }   // 未在监听：吞掉，别让画布响应
                        ev.Handled = true;

                        // ★★ 2.17.36：Esc 不再承担"取消"，改成可正常录入的按键 ★★
                        //   用户原话："esc 需要增加一个单独按钮，因为现在 esc 是退出"。
                        //   取消改由旁边的「取消」按钮负责（见下方）。

                        // 退格 = 清空已录按键
                        if (ev.Key == Key.Back)
                        {
                            node.Set(p.Key, ""); MarkDirty(); StopListen(); return;
                        }

                        string mod = ModName(ev.Key);
                        if (mod.Length > 0)
                        {
                            if (!pressedMods.Contains(ev.Key)) pressedMods.Add(ev.Key);
                            lastModDownAt = DateTime.Now;
                            // 只按了修饰键：实时预览 "CTRL +"
                            keyBox.Text = "请按下要发送的按键…（当前 " + string.Join("+", pressedMods.Select(ModName))
                                + (ev.Key == Key.LeftCtrl || ev.Key == Key.RightCtrl
                                    ? "，松开即可只录 CTRL）" : "）");
                            return;
                        }

                        // 主键：拼成 CTRL+ALT+X 这类串，交给 RelayAgent.ParseVk 解析
                        sawMainKey = true;
                        var parts = new List<string>();
                        foreach (var k in pressedMods) parts.Add(ModName(k));
                        parts.Add(KeyNameOf(ev.Key, ev));
                        string spec = string.Join("+", parts.Where(s => !string.IsNullOrEmpty(s)));
                        if (spec.Length == 0) return;
                        node.Set(p.Key, spec);
                        MarkDirty();
                        StopListen();
                    };

                    // ★★ 修饰键**单独录入**：松开时若没按过任何主键，就把这个修饰键本身录进去 ★★
                    //   用户原话："shift ctrl 无法单独录入"。
                    //   原来只按修饰键永远只是"预览"，必须再按一个主键才能结束 ——
                    //   于是根本录不进单独的 SHIFT / CTRL / ALT。
                    keyBox.PreviewKeyUp += (_, ev) =>
                    {
                        if (!listening) { ev.Handled = true; return; }
                        ev.Handled = true;

                        string mod = ModName(ev.Key);
                        if (mod.Length == 0) return;
                        if (sawMainKey) return;                     // 组合键已在 KeyDown 里处理
                        if (pressedMods.Count != 1) return;         // 同时按住多个修饰键时不算（避免误录）
                        if ((DateTime.Now - lastModDownAt).TotalMilliseconds < 30) return;  // 与组合键的快速按下区分

                        node.Set(p.Key, mod);
                        MarkDirty();
                        StopListen();
                    };

                    Render();
                    block.Children.Add(keyBox);

                    // ★ 2.17.36：独立的「取消 / 清空」按钮 ★
                    //   原来靠 Esc 退出监听，等于把 Esc 这个按键"占用"了，
                    //   用户就没法把 Esc 本身录进去（而 Esc 恰恰是常用的关闭键）。
                    //   现在取消交给按钮，Esc 变成可以正常录入的按键。
                    var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
                    var btnCancel = new Button
                    {
                        Style = (Style)FindResource("PillButton"),
                        Height = 24, MinWidth = 60, Padding = new Thickness(9, 0, 9, 0),
                        Content = "取消录入",
                        Background = UiBrush.Get("TextPrimary", 0x22),
                        BorderBrush = UiBrush.Get("TextPrimary", 0x40),
                        ToolTip = "退出按键监听（不改变已录内容）"
                    };
                    btnCancel.Click += (_, __) => StopListen();
                    btnRow.Children.Add(btnCancel);

                    var btnClear = new Button
                    {
                        Style = (Style)FindResource("PillButton"),
                        Height = 24, MinWidth = 60, Padding = new Thickness(9, 0, 9, 0),
                        Margin = new Thickness(6, 0, 0, 0),
                        Content = "清空",
                        Background = UiBrush.Get("TextPrimary", 0x22),
                        BorderBrush = UiBrush.Get("TextPrimary", 0x40),
                        ToolTip = "清掉已录的按键"
                    };
                    btnClear.Click += (_, __) =>
                    {
                        node.Set(p.Key, "");
                        MarkDirty();
                        listening = false;
                        pressedMods.Clear();
                        Render();
                    };
                    btnRow.Children.Add(btnClear);
                    block.Children.Add(btnRow);

                    _propUi.Add(keyBox);
                    break;
                }

                case FlowParamKind.CursorPick:
                {
                    // ★★ 2.17.38：图片点选 —— 缩略图只做预览，点开**弹大窗**点选 ★★
                    //
                    //   2.17.37 的三处问题（用户实测）：
                    //     · 蓝色标记不跟随：pickMark 靠 Margin 定位，而 Image 是
                    //       Stretch=Uniform + Left 对齐，图片实际显示区域 ≠ 元素区域，
                    //       按比例算出的 Margin 必然对不上；
                    //     · 坐标没自动填入：点击坐标取在 previewImg 上，点在留白区就
                    //       return 了，而且写完节点没有刷新 X/Y 输入框；
                    //     · 预览图太小（MaxHeight=240 挤在 220px 宽的面板里），根本瞄不准。
                    //
                    //   现在：缩略图只显示"当前点在哪"；点它打开大窗口，
                    //   按尽量大的尺寸显示截图并点选，点完自动关闭，
                    //   坐标写回节点、刷新 X/Y 输入框、缩略图上的标记也重画。
                    var thumbBorder = new Border
                    {
                        MinHeight = 64,
                        Margin = new Thickness(0, 6, 0, 0),
                        CornerRadius = new CornerRadius(8),
                        Background = UiBrush.Get("TextPrimary", 0x22),
                        BorderThickness = new Thickness(1),
                        BorderBrush = UiBrush.Get("TextPrimary", 0x40),
                        Padding = new Thickness(4),
                        Cursor = Cursors.Hand
                    };
                    var thumbGrid = new Grid();
                    var thumbImg = new Image { Stretch = Stretch.Uniform, MaxHeight = 120 };
                    var thumbMark = new System.Windows.Shapes.Ellipse
                    {
                        Width = 12, Height = 12,
                        Stroke = UiBrush.Get("DesktopAccent"),
                        StrokeThickness = 2,
                        Fill = UiBrush.Get("DesktopAccent", 0x66),
                        Visibility = Visibility.Collapsed,
                        IsHitTestVisible = false,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Top
                    };
                    var thumbHint = new TextBlock
                    {
                        Text = "还没有选图。点「选择截图…」，再点这张缩略图放大后选点。",
                        FontSize = 10.5, TextWrapping = TextWrapping.Wrap,
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = UiBrush.Get("TextSecondary")
                    };
                    var thumbTip = new TextBlock
                    {
                        Text = "点击图片放大选点",
                        FontSize = 9.5,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Margin = new Thickness(0, 0, 4, 2),
                        Foreground = UiBrush.Get("DesktopAccent"),
                        IsHitTestVisible = false,
                        Visibility = Visibility.Collapsed
                    };
                    thumbGrid.Children.Add(thumbImg);
                    thumbGrid.Children.Add(thumbMark);
                    thumbGrid.Children.Add(thumbHint);
                    thumbGrid.Children.Add(thumbTip);
                    thumbBorder.Child = thumbGrid;

                    var coordText = new TextBlock
                    {
                        FontSize = 10.5, Margin = new Thickness(0, 6, 0, 0),
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = UiBrush.Get("MintBrush")
                    };

                    // 目标分辨率与实际执行时的坐标换算一致。
                    (int w, int h) TargetResolution()
                    {
                        try
                        {
                            var acct = FlowActionBinding.ResolveTarget(node, _flow.AccountId, _cfg, out _);
                            if (acct != null && ReferenceEquals(QuickActionPlan.ConfiguredPrimaryAccount(_cfg), acct) &&
                                QuickActionPlan.ResolveCurrentPrimarySession() is { } primary &&
                                QuickActionPlan.CanUseCurrentPrimarySession(acct, primary))
                            {
                                var local = SoulLink.Relay.RelayAgent.Execute(new SoulLink.Relay.RelayAgent.Request { Cmd = "cursor" });
                                if (local.ScreenWidth > 0 && local.ScreenHeight > 0)
                                    return (local.ScreenWidth, local.ScreenHeight);
                            }
                            var st = acct != null ? AccountStateCenter.Get(acct.Id) : null;
                            var relay = st != null && st.SessionId > 0 ? RelayClient.FindBySession(st.SessionId) : null;
                            if (relay != null && relay.ScreenWidth > 0 && relay.ScreenHeight > 0)
                                return (relay.ScreenWidth, relay.ScreenHeight);
                        }
                        catch { }
                        return (1920, 1080);
                    }

                    // 把 X/Y 两个输入框刷成节点里的值（用户指出的"没自动填入"）
                    void SyncXYBoxes()
                    {
                        foreach (var ui in _propUi)
                        {
                            if (ui is TextBox tb && tb.Tag is string tag)
                            {
                                if (tag == "x" || tag == "y")
                                    tb.Text = node.Get(tag, tag == "x" ? "960" : "540");
                            }
                        }
                    }

                    // 缩略图上画标记：用 Image 的**实际绘制区域**换算，而不是元素区域
                    void PlaceThumbMark()
                    {
                        double nx = node.GetDouble("pickX", -1), ny = node.GetDouble("pickY", -1);
                        if (thumbImg.Source == null || nx < 0 || nx > 1 || ny < 0 || ny > 1)
                        {
                            thumbMark.Visibility = Visibility.Collapsed;
                            return;
                        }
                        double srcW = thumbImg.Source.Width, srcH = thumbImg.Source.Height;
                        double boxW = thumbImg.ActualWidth, boxH = thumbImg.ActualHeight;
                        if (srcW <= 0 || srcH <= 0 || boxW <= 0 || boxH <= 0) return;
                        // Stretch=Uniform：按较小比例缩放，图片居中显示
                        double scale = Math.Min(boxW / srcW, boxH / srcH);
                        double drawW = srcW * scale, drawH = srcH * scale;
                        double offX = (boxW - drawW) / 2.0, offY = (boxH - drawH) / 2.0;
                        thumbMark.Margin = new Thickness(nx * drawW + offX - 6, ny * drawH + offY - 6, 0, 0);
                        thumbMark.Visibility = Visibility.Visible;
                    }

                    void RenderPick()
                    {
                        string img = node.Get("image");
                        bool hasImg = img.Length > 0 && File.Exists(img);
                        thumbHint.Visibility = hasImg ? Visibility.Collapsed : Visibility.Visible;
                        thumbTip.Visibility = hasImg ? Visibility.Visible : Visibility.Collapsed;
                        thumbImg.Source = null;
                        thumbImg.Visibility = hasImg ? Visibility.Visible : Visibility.Collapsed;
                        if (hasImg)
                        {
                            try
                            {
                                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                                bmp.BeginInit();
                                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                                bmp.UriSource = new Uri(img, UriKind.Absolute);
                                bmp.EndInit();
                                thumbImg.Source = bmp;
                            }
                            catch { thumbHint.Visibility = Visibility.Visible; }
                        }
                        var (tw, th) = TargetResolution();
                        double nx = node.GetDouble("pickX", -1), ny = node.GetDouble("pickY", -1);
                        if (nx >= 0 && nx <= 1 && ny >= 0 && ny <= 1)
                        {
                            int px = (int)Math.Round(nx * tw), py = (int)Math.Round(ny * th);
                            coordText.Text = "将点击 (" + px + ", " + py + ") ［按 " + tw + "×" + th + " 换算］";
                        }
                        else coordText.Text = hasImg ? "" : "";
                        // 布局完成后才有 ActualWidth，这里排队一次
                        Dispatcher.BeginInvoke(new Action(() => PlaceThumbMark()),
                            System.Windows.Threading.DispatcherPriority.Loaded);
                    }

                    thumbImg.SizeChanged += (_, __) => PlaceThumbMark();

                    // 点缩略图 → 打开大窗口点选
                    thumbBorder.MouseLeftButtonDown += (_, __) =>
                    {
                        string img = node.Get("image");
                        if (img.Length == 0 || !File.Exists(img)) return;
                        OpenCursorPickWindow(node, img, p.Key, TargetResolution, () =>
                        {
                            MarkDirty();
                            RenderPick();
                            SyncXYBoxes();
                        });
                    };

                    var btnRow2 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
                    var btnPick = new Button
                    {
                        Style = (Style)FindResource("PillButton"),
                        Height = 26, MinWidth = 92, Padding = new Thickness(10, 0, 10, 0),
                        Content = "选择截图…",
                        Background = UiBrush.Get("DesktopAccent", 0x30),
                        BorderBrush = UiBrush.Get("DesktopAccent", 0x90)
                    };
                    btnPick.Click += (_, __) =>
                    {
                        var dlg = new Microsoft.Win32.OpenFileDialog
                        {
                            Title = "选择一张该账号当前画面的截图",
                            Filter = "图片 (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp|所有文件 (*.*)|*.*"
                        };
                        if (dlg.ShowDialog() != true) return;
                        node.Set("image", dlg.FileName);
                        node.Set("pickX", "");
                        node.Set("pickY", "");
                        MarkDirty();
                        RenderPick();
                    };
                    btnRow2.Children.Add(btnPick);

                    var btnClearPick = new Button
                    {
                        Style = (Style)FindResource("PillButton"),
                        Height = 26, MinWidth = 72, Padding = new Thickness(10, 0, 10, 0),
                        Margin = new Thickness(6, 0, 0, 0),
                        Content = "清除选点",
                        Background = UiBrush.Get("TextPrimary", 0x22),
                        BorderBrush = UiBrush.Get("TextPrimary", 0x40)
                    };
                    btnClearPick.Click += (_, __) =>
                    {
                        node.Set("pickX", "");
                        node.Set("pickY", "");
                        MarkDirty();
                        RenderPick();
                    };
                    btnRow2.Children.Add(btnClearPick);

                    RenderPick();
                    block.Children.Add(btnRow2);
                    block.Children.Add(thumbBorder);
                    block.Children.Add(coordText);
                    _propUi.Add(thumbBorder);
                    break;
                }

                case FlowParamKind.FilePath:
                {
                    // 程序路径：可直接输入，也可用「浏览…」从磁盘选择
                    var row = new Grid { Margin = new Thickness(0, 6, 0, 0) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var box = new TextBox
                    {
                        Text = node.Get(p.Key, p.Default), MinHeight = 32,
                        Style = (Style)FindResource("InlineTextBox"),
                        VerticalContentAlignment = VerticalAlignment.Center
                    };
                    AutomationProperties.SetLabeledBy(box, label);
                    box.TextChanged += (_, __) =>
                    {
                        node.Set(p.Key, box.Text ?? "");
                        if (node.Type == FlowNodeType.ActLaunchProcess) UpdateProgramLaunchModeEditor(node);
                        MarkDirty();
                    };
                    Grid.SetColumn(box, 0);
                    var browse = new Button
                    {
                        Content = "浏览…", Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 5, 10, 5),
                        Style = (Style)FindResource("GhostButton"), FontSize = 11
                    };
                    browse.Click += (_, __) =>
                    {
                        var dlg = new Microsoft.Win32.OpenFileDialog
                        {
                            Title = node.Type == FlowNodeType.ActShell ? "选择 BAT 文件" : "选择程序或脚本",
                            Filter = node.Type == FlowNodeType.ActShell ? "批处理 (*.bat)|*.bat" : "程序和批处理 (*.exe;*.bat;*.cmd)|*.exe;*.bat;*.cmd",
                            CheckFileExists = true
                        };
                        try
                        {
                            if (dlg.ShowDialog(this) == true)
                            {
                                box.Text = dlg.FileName;
                                node.Set(p.Key, dlg.FileName);
                                MarkDirty();
                            }
                        }
                        catch { }
                    };
                    Grid.SetColumn(browse, 1);
                    row.Children.Add(box); row.Children.Add(browse);
                    if (node.Type == FlowNodeType.ActShell) RegisterField(p.Key, box);
                    block.Children.Add(row);
                    _propUi.Add(box); _propUi.Add(browse);
                    break;
                }

                case FlowParamKind.ProcessName:
                {
                    // 进程名：可从当前运行中的程序里挑，也可手填
                    var row = new Grid { Margin = new Thickness(0, 6, 0, 0) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var box = new TextBox
                    {
                        Text = node.Get(p.Key, p.Default), MinHeight = 32,
                        Style = (Style)FindResource("InlineTextBox"),
                        VerticalContentAlignment = VerticalAlignment.Center
                    };
                    box.TextChanged += (_, __) => { node.Set(p.Key, box.Text ?? ""); MarkDirty(); };
                    Grid.SetColumn(box, 0);
                    var pick = new Button
                    {
                        Content = "选程序…", Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 5, 10, 5),
                        Style = (Style)FindResource("GhostButton"), FontSize = 11,
                        ToolTip = "从当前运行的进程中挑选"
                    };
                    pick.Click += (_, __) =>
                    {
                        try
                        {
                            // 用目标账号会话里的真实程序列表，避免手打错进程名
                            var target = node.Get("user");
                            if (target.Length == 0) target = _account.UserName;
                            var picker = new ProcessPickerWindow(target) { Owner = this };
                            if (picker.ShowDialog() == true && picker.Selected != null)
                            {
                                box.Text = picker.Selected.Name;
                                node.Set(p.Key, picker.Selected.Name);
                                MarkDirty();
                            }
                        }
                        catch (Exception ex) { ThemedMessage.Info(this, "提示", "选择程序失败：" + ex.Message); }
                    };
                    Grid.SetColumn(pick, 1);
                    row.Children.Add(box); row.Children.Add(pick);
                    block.Children.Add(row);
                    _propUi.Add(box); _propUi.Add(pick);
                    break;
                }

                case FlowParamKind.Select:
                {
                    // ★ 固定选项下拉：值域是枚举的参数不该让用户手打
                    //   （手打容易写错：finished / Finished / 完成 都可能）。
                    var combo = new ComboBox
                    {
                        Height = 36,
                        Margin = new Thickness(0, 6, 0, 0),
                        Padding = new Thickness(10, 0, 6, 0),
                        FontSize = 12.5,
                        Foreground = UiBrush.Get("TextPrimary"),
                        Background = UiBrush.Get("TextPrimary", 0x30),
                        BorderBrush = UiBrush.Get("TextPrimary", 0x30),
                        BorderThickness = new Thickness(1)
                    };

                    bool launchMode = p.Key == FlowNodeCatalog.LaunchModeKey;
                    string curVal = launchMode
                        ? IsBatchProgram(node) ? FlowNodeCatalog.LaunchModeHiddenBat
                            : FlowNodeCatalog.ReadLaunchMode(node)
                        : node.Get(p.Key, p.Default);
                    var opts = p.Options != null && p.Options.Count > 0
                        ? p.Options : new System.Collections.Generic.List<string>();
                    bool coopRole = p.Key == "role" && node.Type is FlowNodeType.ActCoopWaitRoomJoin or FlowNodeType.ActCoopWaitRoomOffline;
                    if (coopRole)
                    {
                        string id = FlowActionBinding.ResolveTarget(node, _flow.AccountId, _cfg, out _)?.Id ?? "";
                        curVal = FlowNodeCatalog.ReadCoopRole(node);
                        opts = opts.Concat(CoopMainOnlineRuntime.RoleOptions(id)).ToList();
                        if (CoopMainOnlineRuntime.IsGenerated(_flow) && node.Id == CoopMainOnlinePlan.Join ||
                            CoopAlternateOnlinePlan.IsGenerated(_flow) && node.Id == CoopAlternateOnlinePlan.Join)
                            combo.IsEnabled = false;
                        AutomationProperties.SetName(combo, p.Label);
                    }

                    bool matched = false;
                    foreach (var raw in opts)
                    {
                        string text = raw, val = raw;
                        int bar = raw.IndexOf('|');
                        if (bar >= 0) { text = raw.Substring(0, bar); val = raw.Substring(bar + 1); }

                        var item = new ComboBoxItem { Content = text, Tag = val };
                        combo.Items.Add(item);
                        if (!matched && string.Equals(val, curVal, StringComparison.OrdinalIgnoreCase))
                        { item.IsSelected = true; matched = true; }
                    }

                    // 当前值不在选项里（老数据/手填过）→ 补一项，避免静默改值
                    if (!matched)
                    {
                        var extra = new ComboBoxItem
                        {
                            Content = string.IsNullOrEmpty(curVal) ? "（未选择）" : coopRole
                                ? "原角色绑定不可用，请重新选择" : curVal,
                            Tag = curVal
                        };
                        combo.Items.Add(extra);
                        extra.IsSelected = true;
                    }

                    combo.SelectionChanged += (_, __) =>
                    {
                        if (combo.SelectedItem is ComboBoxItem it)
                        {
                            node.Set(p.Key, it.Tag as string ?? "");
                            if (node.Type == FlowNodeType.ActShell && p.Key == "shellMode") UpdateShellFields(node);
                            if (node.Type == FlowNodeType.TrigSchedule && p.Key == "recurrence")
                                OnScheduleRecurrenceChanged(node, combo);
                            MarkDirty();
                            Canvas.Redraw();
                        }
                    };
                    if (FlowNodeCatalog.IsSystemCommand(node.Type))
                    {
                        AutomationProperties.SetLabeledBy(combo, label);
                        RegisterField(p.Key, combo);
                    }
                    if (node.Type == FlowNodeType.TrigSchedule || launchMode) RegisterField(p.Key, combo);
                    if (launchMode) System.Windows.Automation.AutomationProperties.SetName(combo, p.Label);
                    block.Children.Add(combo);
                    if (launchMode) UpdateProgramLaunchModeEditor(node);
                    _propUi.Add(combo);
                    break;
                }

                case FlowParamKind.UserPicker:
                {
                    var combo = new ComboBox
                    {
                        Height = 36,
                        Margin = new Thickness(0, 6, 0, 0),
                        Padding = new Thickness(10, 0, 6, 0),
                        FontSize = 12.5,
                        Foreground = UiBrush.Get("TextPrimary"),
                        Background = UiBrush.Get("TextPrimary", 0x30),
                        BorderBrush = UiBrush.Get("TextPrimary", 0x30),
                        BorderThickness = new Thickness(1)
                    };
                    // ★ 用户要求：依赖日志数据的节点，**不列出未绑定 BGI 路径的账号**。
                    //   否则会出现"能选中、但运行时永远拿不到数据"的静默失配。
                    bool needsBound = BgiDataDependency.NeedsBoundBgi(node.Type);

                    string selfUser = _account.UserName;
                    bool unbound = needsBound && !IsDraftBgiBound(selfUser);
                    bool recording = FlowNodeCatalog.IsRecording(node.Type);
                    bool Selectable(Account a) => !recording ||
                        (AccountScope.UsesLocalDelivery(a) && !AccountScope.IsPrimaryUser(a, _cfg));
                    combo.Items.Add(new ComboBoxItem { Content = $"所属会话 · {selfUser}", Tag = "",
                        IsEnabled = Selectable(_account) });
                    var candidates = AccountScope.Accounts(_cfg).Where(a => !needsBound || IsDraftBgiBound(a.UserName));
                    foreach (var a in candidates.Where(Selectable))
                        combo.Items.Add(new ComboBoxItem
                        {
                            Content = a.UserName + (string.IsNullOrWhiteSpace(a.DisplayName) ? "" : "　" + a.DisplayName),
                            Tag = a.UserName
                        });

                    string cur = node.Get(p.Key);
                    var saved = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
                        string.Equals(item.Tag as string, cur, StringComparison.OrdinalIgnoreCase));
                    if (saved == null)
                    {
                        saved = new ComboBoxItem { Content = cur + "（当前不可选）", Tag = cur, IsEnabled = !recording };
                        combo.Items.Add(saved);
                    }
                    combo.SelectedItem = saved;
                    RegisterField(p.Key, combo);
                    if (unbound && cur.Length == 0)
                        block.Children.Add(new TextBlock
                        {
                            Text = "所属会话尚未绑定 BGI 路径。", TextWrapping = TextWrapping.Wrap,
                            Foreground = UiBrush.Get("AmberBrush"), Margin = new Thickness(0, 4, 0, 0)
                        });

                    combo.SelectionChanged += (_, __) =>
                    {
                        if (combo.SelectedItem is ComboBoxItem it)
                        {
                            node.Set(p.Key, it.Tag as string ?? "");
                            MarkDirty(); Canvas.Redraw();
                            // 同一账号只重建一次，避免 A/B 切换时递归刷新
                            Dispatcher.InvokeAsync(() => ShowPropPanel(node));
                        }
                    };
                    block.Children.Add(combo);
                    _propUi.Add(combo);
                    break;
                }

                case FlowParamKind.OneDragonPicker:
                {
                    var combo = new ComboBox
                    {
                        Height = 36,
                        Margin = new Thickness(0, 6, 0, 0),
                        Padding = new Thickness(10, 0, 6, 0),
                        FontSize = 12.5,
                        Foreground = UiBrush.Get("TextPrimary"),
                        Background = UiBrush.Get("TextPrimary", 0x30),
                        BorderBrush = UiBrush.Get("TextPrimary", 0x30),
                        BorderThickness = new Thickness(1)
                    };
                    combo.Items.Add(new ComboBoxItem { Content = "（页面选定的那条）", Tag = "" });
                    foreach (var n in ListBgiConfigs("OneDragon", node.Get("user")))
                        combo.Items.Add(new ComboBoxItem { Content = n, Tag = n });

                    string cur = node.Get(p.Key);
                    foreach (ComboBoxItem it in combo.Items)
                        if ((it.Tag as string) == cur) { it.IsSelected = true; break; }
                    if (combo.SelectedIndex < 0)
                    {
                        var saved = new ComboBoxItem { Content = cur, Tag = cur };
                        combo.Items.Add(saved);
                        saved.IsSelected = true;
                    }

                    combo.SelectionChanged += (_, __) =>
                    {
                        if (combo.SelectedItem is ComboBoxItem it)
                        {
                            node.Set(p.Key, it.Tag as string ?? "");
                            MarkDirty();
                            Canvas.Redraw();
                        }
                    };
                    RegisterField(p.Key, combo);
                    block.Children.Add(combo);
                    _propUi.Add(combo);
                    break;
                }

                case FlowParamKind.ScriptGroupPicker:
                {
                    var combo = new ComboBox
                    {
                        Height = 36,
                        Margin = new Thickness(0, 6, 0, 0),
                        Padding = new Thickness(10, 0, 6, 0),
                        FontSize = 12.5,
                        Foreground = UiBrush.Get("TextPrimary"),
                        Background = UiBrush.Get("TextPrimary", 0x30),
                        BorderBrush = UiBrush.Get("TextPrimary", 0x30),
                        BorderThickness = new Thickness(1)
                    };
                    combo.Items.Add(new ComboBoxItem { Content = "（未选择）", Tag = "" });
                    string savedGroup = node.Get(p.Key).Trim().Trim('"');
                    string groupUser = node.Get("user").Trim();
                    var groupNames = ListBgiConfigs("ScriptGroup", groupUser).ToList();
                    if (savedGroup.Length > 0 && !groupNames.Contains(savedGroup, StringComparer.OrdinalIgnoreCase)) groupNames.Insert(0, savedGroup);
                    foreach (var n in groupNames)
                        combo.Items.Add(new ComboBoxItem { Content = n, Tag = n });

                    // ★★ 2.17.48：读不到配置组时必须**说清为什么**。★★
                    //   用户原话：「未能从数据中心获取配置组名称」—— 原来是静默只剩一个
                    //   「（未选择）」，用户完全不知道是账号没选、账号没绑 BGI 路径，
                    //   还是 BGI 目录下真的没有 ScriptGroup。三种情况分开提示。
                    if (groupNames.Count == 0)
                    {
                        var data = DraftBgiData(string.IsNullOrWhiteSpace(groupUser) ? _account.UserName : groupUser);
                        string why;
                        if (string.IsNullOrWhiteSpace(groupUser) && string.IsNullOrWhiteSpace(_account.UserName))
                            why = "先在上面选择「目标用户」。";
                        else if (string.IsNullOrWhiteSpace(data.ExePath))
                            why = "账号「" + (string.IsNullOrWhiteSpace(groupUser) ? _account.UserName : groupUser)
                                + "」还没有绑定 BetterGI 路径，读不到配置组。请用下面的「选择 BGI 程序…」指定。";
                        else if (data.ScriptGroups.Count == 0)
                            why = "已读取 " + data.RootPath + "\\User\\ScriptGroup，但里面没有 *.json 配置组。";
                        else
                            why = data.Error;

                        block.Children.Add(new TextBlock
                        {
                            Text = "未能从数据中心获取配置组名称：" + why,
                            FontSize = 10,
                            TextWrapping = TextWrapping.Wrap,
                            Foreground = UiBrush.Get("AmberBrush"),
                            Margin = new Thickness(0, 6, 0, 0)
                        });
                    }

                    string cur = node.Get(p.Key);
                    foreach (ComboBoxItem it in combo.Items)
                        if ((it.Tag as string) == cur) { it.IsSelected = true; break; }
                    // 旧配置已选择时必须选中，不能因为目录未读取就清空。
                    if (combo.SelectedIndex < 0 && cur.Length > 0)
                    { var saved = new ComboBoxItem { Content = cur, Tag = cur }; combo.Items.Add(saved); saved.IsSelected = true; }

                    combo.SelectionChanged += (_, __) =>
                    {
                        if (combo.SelectedItem is ComboBoxItem it)
                        {
                            node.Set(p.Key, it.Tag as string ?? "");
                            MarkDirty(); Canvas.Redraw();
                        }
                    };
                    block.Children.Add(combo);
                    _propUi.Add(combo);
                    break;
                }

                case FlowParamKind.ActionPicker:
                {
                    var combo = new ComboBox
                    {
                        Height = 36,
                        Margin = new Thickness(0, 6, 0, 0),
                        Padding = new Thickness(10, 0, 6, 0),
                        FontSize = 12.5,
                        Foreground = UiBrush.Get("TextPrimary"),
                        Background = UiBrush.Get("TextPrimary", 0x30),
                        BorderBrush = UiBrush.Get("TextPrimary", 0x30),
                        BorderThickness = new Thickness(1)
                    };
                    var target = FlowActionBinding.ResolveTarget(node, _flow.AccountId, _cfg, out string targetError);
                    var actions = target == null ? Array.Empty<ActionItem>() : FlowActionBinding.Choices(_cfg, target).ToArray();
                    string emptyHint = target == null ? targetError : actions.Length == 0 ? "该目标账号暂无可选的快捷动作。" : "";
                    var warning = new TextBlock
                    {
                        Text = emptyHint,
                        Foreground = UiBrush.Get("AmberBrush"),
                        FontSize = 10,
                        Margin = new Thickness(0, 6, 0, 0),
                        TextWrapping = TextWrapping.Wrap
                    };

                    combo.Items.Add(new ComboBoxItem { Content = "（未选择）", Tag = "" });
                    foreach (var action in actions)
                        combo.Items.Add(new ComboBoxItem { Content = action.Name, Tag = action.Id });

                    string cur = node.Get(p.Key);
                    var selected = combo.Items.Cast<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == cur);
                    ComboBoxItem? savedReference = null;
                    if (selected == null)
                    {
                        savedReference = new ComboBoxItem { Content = "（原引用待修正）", Tag = cur, IsEnabled = false };
                        combo.Items.Add(savedReference);
                        selected = savedReference;
                        if (target != null)
                        {
                            FlowActionBinding.ResolveAction(cur, target, _cfg, out string actionError);
                            warning.Text = actionError;
                        }
                    }
                    combo.SelectedItem = selected;
                    warning.Visibility = warning.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

                    combo.SelectionChanged += (_, __) =>
                    {
                        if (combo.SelectedItem is ComboBoxItem it && it != savedReference)
                        {
                            node.Set(p.Key, it.Tag as string ?? "");
                            if (savedReference != null) savedReference.Visibility = Visibility.Collapsed;
                            warning.Text = emptyHint;
                            warning.Visibility = emptyHint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                            MarkDirty();
                            Canvas.Redraw();
                        }
                    };
                    RegisterField(p.Key, combo);
                    block.Children.Add(combo);
                    block.Children.Add(warning);
                    _propUi.Add(combo);
                    break;
                }

                default: // Text / Number
                {
                    // ★ 高度 34 + GlassTextBox 的 Padding(12,9) 会把内容区压到只剩 16px，
                    //   文字几乎看不见（用户实测"输入框是隐形的"）。
                    //   这里减小内边距并显式设前景色，保证清晰可读。
                    var tb = new TextBox
                    {
                        Text = node.Type == FlowNodeType.TrigSchedule && p.Key == "time"
                            ? PlcSchedule.ClockText(node) : node.Get(p.Key, p.Default),
                        Height = 36,
                        Margin = new Thickness(0, 6, 0, 0),
                        Style = (Style)FindResource("GlassTextBox"),
                        Padding = new Thickness(10, 0, 10, 0),
                        VerticalContentAlignment = VerticalAlignment.Center,
                        FontSize = 12.5,
                        Foreground = UiBrush.Get("TextPrimary"),
                        CaretBrush = UiBrush.Get("CyanBrush"),
                        Background = UiBrush.Get("TextPrimary", 0x30),
                        BorderBrush = UiBrush.Get("TextPrimary", 0x30),
                        BorderThickness = new Thickness(1),
                        // ★ 2.17.38：把参数名挂在 Tag 上，图片点选后要回来刷新 X/Y 显示
                        Tag = p.Key
                    };
                    if (node.Type == FlowNodeType.ActShell && p.Key == "command")
                    {
                        tb.Height = 140;
                        tb.AcceptsReturn = true;
                        tb.VerticalContentAlignment = VerticalAlignment.Top;
                        tb.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                        tb.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
                        tb.Padding = new Thickness(8);
                        RegisterField(p.Key, tb);
                    }
                    AutomationProperties.SetLabeledBy(tb, label);
                    tb.TextChanged += (_, __) =>
                    {
                        node.Set(p.Key, tb.Text ?? "");
                        MarkDirty();
                        Canvas.Redraw();
                    };
                    if (node.Type == FlowNodeType.TrigSchedule) RegisterField(p.Key, tb);
                    block.Children.Add(tb);
                    _propUi.Add(tb);
                    break;
                }
            }

            if (!string.IsNullOrEmpty(p.Hint))
            {
                block.Children.Add(new TextBlock
                {
                    Text = p.Hint,
                    FontSize = 10.5,
                    Foreground = UiBrush.Get("TextSecondary"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 0)
                });
            }

            if (!_fieldTargets.ContainsKey(p.Key) && FirstEditor(block) is { } editor)
                _fieldTargets.Add(p.Key, editor);
            PropPanel.Children.Add(block);

            static Control? FirstEditor(Panel container)
            {
                foreach (UIElement child in container.Children)
                {
                    if (child is Control { Focusable: true } control) return control;
                    if (child is Panel group && FirstEditor(group) is { } nested) return nested;
                }
                return null;
            }
        }

        private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
        {
            while (d != null)
            {
                if (d is T found) return found;
                d = d is ContentElement content
                    ? ContentOperations.GetParent(content) ?? (content as FrameworkContentElement)?.Parent
                    : VisualTreeHelper.GetParent(d);
            }
            return null;
        }

        private void TitleRow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is DependencyObject d
                && (FindAncestor<TextBox>(d) != null || FindAncestor<ComboBox>(d) != null
                    || FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(d) != null)) return;
            if (e.ClickCount == 2) ToggleMaximize();
            else if (WindowState != WindowState.Maximized) DragMove();
        }

        private static bool IsBatchProgram(FlowNode node) => node.Type == FlowNodeType.ActLaunchProcess &&
            SystemLauncher.IsBatchFile(node.Get("path").Trim().Trim('"'));

        private void UpdateProgramLaunchModeEditor(FlowNode node)
        {
            if (!_fieldTargets.TryGetValue(FlowNodeCatalog.LaunchModeKey, out var editor) ||
                editor is not ComboBox combo || combo.Parent is not StackPanel block) return;

            block.Visibility = FlowNodeCatalog.IsBgiAssistantEnabled(node.Get(FlowNodeCatalog.BgiQueueModeKey))
                ? Visibility.Collapsed : Visibility.Visible;
            bool batchFile = IsBatchProgram(node);
            combo.IsEnabled = !batchFile;
            if (batchFile)
                combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item =>
                    Equals(item.Tag, FlowNodeCatalog.LaunchModeHiddenBat));
        }

        /// <summary>这些执行器要启动 BGI，需要知道 BGI 在哪。</summary>
        private static bool UsesBgi(FlowNodeType t) => t switch
        {
            FlowNodeType.ActStartBgi => true,
            FlowNodeType.ActStartOneDragon => true,
            FlowNodeType.ActStartGroups => true,
            FlowNodeType.ActStopBgi => true,
            _ => false
        };

        /// <summary>
        /// 显示并允许修改 BGI 程序路径。
        /// ★ 用户要求：路径必须展示出来让用户确认是否有误。
        /// 解析顺序：该节点的用户 → 流程绑定账号 → 第一个有路径的账号。
        /// </summary>
        private void AddBgiPathEditor(FlowNode node)
        {
            var block = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };

            block.Children.Add(new TextBlock
            {
                Text = "BGI 程序路径",
                FontSize = 10.5,
                Foreground = UiBrush.Get("TextMuted"),
                TextWrapping = TextWrapping.Wrap
            });

            // 当前生效的路径
            string user = node.Get("user").Trim();
            if (user.Length == 0) user = _account.UserName;

            // ★ 统一走解析器
            string path = DraftBgiPath(user);
            // 只读当前目标账号的路径，不使用其它账号兜底。
            if (!string.IsNullOrEmpty(path) && !File.Exists(path)) path = "";

            var box = new TextBox
            {
                Text = path,
                IsReadOnly = true,
                Height = 58,
                Margin = new Thickness(0, 5, 0, 0),
                Style = (Style)FindResource("GlassTextBox"),
                Padding = new Thickness(10, 3, 10, 3),
                FontSize = 10.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = string.IsNullOrEmpty(path)
                    ? UiBrush.Get("RoseBrush")
                    : UiBrush.Get("MintBrush"),
                Background = UiBrush.Get("TextPrimary", 0x30),
                BorderBrush = UiBrush.Get("TextPrimary", 0x30),
                BorderThickness = new Thickness(1)
            };

            if (string.IsNullOrEmpty(path))
                box.Text = "（还没有配置 BGI 路径，点下面的按钮选择）";

            block.Children.Add(box);

            // 浏览按钮
            var btn = new Button
            {
                Content = "选择 BGI 程序…",
                Style = (Style)FindResource("GhostButton"),
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 7, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                FontSize = 11
            };
            btn.Click += (_, __) =>
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择 BetterGI.exe",
                    Filter = "BetterGI (BetterGI.exe)|BetterGI.exe|可执行文件 (*.exe)|*.exe",
                    CheckFileExists = true
                };
                if (dlg.ShowDialog() != true) return;

                StageBgiPath(user, dlg.FileName);

                box.Text = dlg.FileName;
                box.Foreground = UiBrush.Get("MintBrush");
                MarkDirty();

                // 路径变了，一条龙/配置组列表要重新读
                Dispatcher.InvokeAsync(() => ShowPropPanel(node));
            };
            _bgiPickerButton = btn;
            block.Children.Add(btn);

            // 提示
            block.Children.Add(new TextBlock
            {
                Text = "保存流程时同时更新所选目标用户的路径。",
                FontSize = 9.5,
                Foreground = UiBrush.Get("TextMuted"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 5, 0, 0)
            });

            PropPanel.Children.Add(block);
        }

        private void MarkDirty()
        {
            ClearFieldHighlights();
            if (Canvas.SelectedNode?.Type == FlowNodeType.TrigSchedule)
            {
                SyncDraftRuntime();
                RefreshDailyState();
            }
            RefreshValidateHint();
            RefreshScheduleProgress();
        }

        private void OnSharedBgiDataChanged(string userName)
        {
            Dispatcher.InvokeAsync(() =>
            {
                var selected = Canvas.SelectedNode;
                if (selected != null && selected.Get("user").Length > 0
                    && !selected.Get("user").Equals(userName, StringComparison.OrdinalIgnoreCase)) return;
                if (selected == null && !_account.UserName.Equals(userName, StringComparison.OrdinalIgnoreCase)) return;
                if (selected != null && !FlowNodeCatalog.IsRecording(selected.Type)) ShowPropPanel(selected);
                RefreshValidateHint();
            });
        }

        private List<string> ListBgiConfigs(string sub, string? userName = null)
        {
            string user = string.IsNullOrWhiteSpace(userName) ? _account.UserName : userName;
            var data = DraftBgiData(user);
            return sub.Equals("OneDragon", StringComparison.OrdinalIgnoreCase) ? data.OneDragonConfigs : data.ScriptGroups;
        }

        private void OwnerPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_ready || OwnerPicker.SelectedItem is not ComboBoxItem { Tag: Account owner } ||
                owner.Id == _account.Id) return;
            _account = owner;
            InvalidateNaturalPreview();
            _flow.AccountId = owner.Id;
            SyncDraftRuntime();
            RefreshDailyState();
            MarkDirty();
            ShowPropPanel(Canvas.SelectedNode);
            Canvas.Redraw();
            _ = RefreshConditionPreview();
        }

        private void NameBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_ready || _updatingSuggestedName) return;
            _flow.AutoName = false;
            _flow.Name = NameBox.Text ?? "";
        }

        private void RefreshDailyState()
        {
            if (DailyStateText == null) return;
            var today = _flow.TodayRunState();
            DailyStateText.Text = today.Text;
            DailyStateText.ToolTip = _flow.HasEnd
                ? "每个「当天完成」只暂停与它相连的流程，到达该节点设置的日界后恢复。"
                : "没有「当天完成」节点：每轮结束会重新获取条件，可再次执行。";
            DailyStateText.Foreground = today.WillRun
                ? UiBrush.Get("MintBrush")
                : UiBrush.Get("AmberBrush");
            if (_endTodayControls is { } end)
            {
                _suppressTodayToggle = true;
                try
                {
                    var state = EndRunState(end.Node);
                    end.Toggle.IsChecked = state.WillRun;
                    end.Toggle.IsEnabled = _flow.Enabled && !_flow.Paused;
                    end.Status.Text = state.Text;
                    end.Status.Foreground = UiBrush.Get(state.WillRun ? "MintBrush" : "AmberBrush");
                }
                finally { _suppressTodayToggle = false; }
            }
        }
        private void OnFlowScanned(AutomationFlow flow)
        {
            if (flow.Id != _flow.Id) return;
            var groupScopes = FlowCanvasNodePresentation.CaptureScopes(flow);
            Dispatcher.InvokeAsync(() =>
            {
                SyncDraftRuntime();
                RefreshDailyState();
                if (!HasFlowEdits && FlowEdits.SameOwner(_flow, flow) && ReferenceEquals(flow, CurrentSavedFlow()))
                {
                    Canvas.SetGroupEvidence(groupScopes.Count != 0 || flow.Nodes.Any(node => node.Type == FlowNodeType.ActStartGroups)
                        ? CachedCanvasGroup(flow.AccountId) : null);
                    Canvas.SetLiveStates(flow.RuntimeStates, groupScopes);
                }
            });
        }

        // This reads only a previously validated immutable cache. Never request a new probe
        // from the editor or attribute a same-named task to this particular action.
        private static FlowCanvasNodePresentation.GroupEvidence? CachedCanvasGroup(string accountId)
        {
            if (!AccountStateCenter.IsSnapshotCurrent ||
                AccountStateCenter.Get(accountId) is not { Bound: true, HasSession: true } state ||
                !string.Equals(accountId, state.AccountId, StringComparison.OrdinalIgnoreCase) ||
                BgiRuntimeStatus.ForDisplay(state) is not { Running: true, ExecutionIdentityAvailable: true } snapshot ||
                !string.Equals(snapshot.ExecutionKind, "Group", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(snapshot.ExecutionName)) return null;
            var phase = snapshot.ExecutionStopRequested == true ? FlowCanvasNodePresentation.GroupPhase.Stopping
                : snapshot.TaskPaused ? FlowCanvasNodePresentation.GroupPhase.Paused : FlowCanvasNodePresentation.GroupPhase.Running;
            return new(accountId, state.UserName, snapshot.ExecutionName, phase, Environment.TickCount64);
        }
        private async Task RefreshConditionPreview()
        {
            if (_previewBusy || !IsLoaded || !IsVisible) return;
            // 引导演示期间不要用真实求值覆盖演示中的状态灯。
            if (_guide != null) return;
            SyncDraftRuntime();
            RefreshDailyState();
            RefreshScheduleProgress();
            _previewBusy = true;
            int version = ++_previewVersion;
            try
            {
                int sid = AccountStateCenter.Get(_flow.AccountId)?.SessionId ?? 0;
                var groupScopes = FlowCanvasNodePresentation.CaptureScopes(_flow);
                var states = await FlowPreview.EvaluateAsync(_flow, sid, _cfg).ConfigureAwait(false);
                if (version != _previewVersion) return;
                await Dispatcher.InvokeAsync(() =>
                {
                    if (version == _previewVersion) Canvas.SetLiveStates(states, groupScopes);
                });
            }
            catch { /* 状态预览失败不能影响编辑，也不触发任何动作。 */ }
            finally { _previewBusy = false; }
        }
        internal static bool HasBusinessDaySelector(System.Windows.Controls.ComboBox box)
            => box.Items.Cast<ComboBoxItem>().Any(i => i.Tag as string == "0")
               && box.Items.Cast<ComboBoxItem>().Any(i => i.Tag as string == "4");

        private (bool WillRun, string Text) EndRunState(FlowNode end)
        {
            if (!_flow.Enabled || _flow.Paused) return _flow.TodayRunState();
            return PlcLogic.IsEndComplete(_flow, end, DateTime.Now)
                ? (false, $"该流程今日已停止，日界 {end.DayBoundaryHour:00}:00 后恢复")
                : (true, "该流程今天可以运行");
        }

        /// <summary>END 节点属性：日界选择 + 今日是否已执行 + 手动清除标记。</summary>
        private void AddEndEditors(FlowNode node)
        {
            PropPanel.Children.Add(new TextBlock
            {
                Text = "日界", FontSize = 10.5, Foreground = UiBrush.Get("TextMuted"),
                Margin = new Thickness(0, 12, 0, 0)
            });
            var combo = new ComboBox { Height = 32, Margin = new Thickness(0, 6, 0, 0) };
            combo.Items.Add(new ComboBoxItem { Content = "00:00（自然日）", Tag = "0" });
            combo.Items.Add(new ComboBoxItem { Content = "04:00（凌晨四点）", Tag = "4" });
            SelectByTagValue(combo, node.DayBoundaryHour.ToString());
            combo.SelectionChanged += (_, __) =>
            {
                if (combo.SelectedItem is not ComboBoxItem item || !int.TryParse(item.Tag as string, out int hour)) return;
                if (node.DayBoundaryHour == hour) return;
                node.DayBoundaryHour = hour;
                SyncDraftRuntime();
                RefreshDailyState();
                MarkDirty();
                Canvas.Redraw();
            };
            PropPanel.Children.Add(combo);
            _propUi.Add(combo);

            PropPanel.Children.Add(new TextBlock
            {
                Text = "今日状态", FontSize = 10.5, Foreground = UiBrush.Get("TextMuted"),
                Margin = new Thickness(0, 12, 0, 0)
            });
            var todayState = EndRunState(node);
            var stateText = new TextBlock
            {
                Text = todayState.Text,
                FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
                Foreground = todayState.WillRun
                    ? UiBrush.Get("MintBrush") : UiBrush.Get("AmberBrush")
            };
            PropPanel.Children.Add(stateText);
            // 双向开关：先预览今日状态，保存时交给扫描器应用。
            _suppressTodayToggle = true;
            var todayToggle = new CheckBox
            {
                Content = "今天运行这个流程",
                IsChecked = todayState.WillRun,
                Style = (Style)FindResource("GlassCheckBox"),
                Margin = new Thickness(0, 8, 0, 0), FontSize = 11.5,
                IsEnabled = _mergeDraft?.Joint != true && _flow.Enabled && !_flow.Paused
            };
            todayToggle.ToolTip = _flow.Enabled && !_flow.Paused
                ? "取消勾选＝今天不再运行；重新勾选＝恢复今天运行。保存后生效。"
                : "流程未启用或已暂停，今日不会运行；请先启用流程。";
            void ApplyTodayWanted(bool want)
            {
                var at = DateTime.Now;
                StageToday(node, want, at);
                RefreshDailyState();
                RefreshValidateHint();
            }
            todayToggle.Checked += (_, __) =>
            {
                if (_suppressTodayToggle) return;
                ApplyTodayWanted(true);
            };
            todayToggle.Unchecked += (_, __) =>
            {
                if (_suppressTodayToggle) return;
                ApplyTodayWanted(false);
            };
            _suppressTodayToggle = false;
            _endTodayControls = (node, todayToggle, stateText);
            PropPanel.Children.Add(todayToggle);
        }

        private void EnabledCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (!_ready || _syncingCoopRun) return;
            bool enabled = EnabledCheck.IsChecked == true;
            if (IsCoopSchedule)
                _coopRunEdit = (CurrentSavedFlow() is { Enabled: true, Paused: false }) == enabled ? null : enabled;
            else _flow.Enabled = enabled;
            RefreshDailyState();
            RefreshValidateHint();
        }

        /// <summary>
        /// 把 WPF 的 Key 转成 RelayAgent.ParseVk 认识的名字。
        ///
        /// ★ 必须和 ParseVk 保持同一套词表，否则界面录进去了、发送端解析不出来，
        ///   表现为"录了 F12 但按下去没反应"（这种静默失败最难查）。
        /// </summary>
        /// <summary>
        /// 打开大窗口点选坐标。点完**自动关闭**并把归一化比例写回节点。
        ///
        /// ★ 2.17.38：用户反馈"这个地方太小，点击图片应该展开大图，点击坐标自动关闭"。
        ///
        /// 设计要点：
        ///   · 窗口按图片比例自适应，但不小于视口的 80%，保证能瞄得准；
        ///   · 图上**实时预览**十字线与坐标（鼠标移动时就显示将要点哪）；
        ///   · 单击即确认 → 写回 + 关闭；Esc 或「取消」按钮放弃（这里 Esc 是取消，
        ///     因为它不是在录"按键"）；
        ///   · 归一化比例是**相对图片原始像素**算的，与窗口缩放无关。
        /// </summary>
        private void OpenCursorPickWindow(FlowNode node, string imagePath, string key,
            Func<(int w, int h)> targetResolution, Action onPicked)
        {
            Window win = null;
            try
            {
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(imagePath, UriKind.Absolute);
                bmp.EndInit();

                double srcW = bmp.PixelWidth, srcH = bmp.PixelHeight;
                var (tw, th) = targetResolution();

                // 窗口尺寸：不超过屏幕 85%，保持图片比例
                double maxW = SystemParameters.WorkArea.Width * 0.85;
                double maxH = SystemParameters.WorkArea.Height * 0.85;
                double scale = Math.Min(maxW / srcW, maxH / srcH);
                if (scale > 1) scale = 1;   // 小图不放大
                double winW = Math.Max(480, srcW * scale);
                double winH = Math.Max(360, srcH * scale);

                win = new Window
                {
                    Title = "在截图上点选要点击的位置（单击确认，Esc 取消）",
                    Owner = Window.GetWindow(this),
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Width = winW + 24,
                    Height = winH + 90,
                    Background = UiBrush.Get("DialogSurface"),
                    ResizeMode = ResizeMode.CanResize,
                    ShowInTaskbar = false
                };

                var root = new DockPanel();
                var tip = new TextBlock
                {
                    Text = "在图上点一下要点击的位置（按 " + tw + "×" + th + " 换算）。单击即确认并关闭。",
                    FontSize = 12,
                    Margin = new Thickness(12, 10, 12, 8),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = UiBrush.Get("TextSecondary")
                };
                DockPanel.SetDock(tip, Dock.Top);
                root.Children.Add(tip);

                var pickCanvas = new Canvas
                {
                    Background = UiBrush.Get("DialogSurface"),
                    ClipToBounds = true
                };
                var img = new Image { Source = bmp, Stretch = Stretch.Uniform };
                pickCanvas.Children.Add(img);
                // Image 撑满 canvas，点选坐标按 canvas 尺寸换算是准确的
                img.Width = double.NaN; img.Height = double.NaN;
                System.Windows.Controls.Canvas.SetLeft(img, 0); System.Windows.Controls.Canvas.SetTop(img, 0);

                var cross = new System.Windows.Shapes.Ellipse
                {
                    Width = 18, Height = 18,
                    Stroke = UiBrush.Get("DesktopAccent"),
                    StrokeThickness = 2,
                    Fill = UiBrush.Get("DesktopAccent", 0x50),
                    IsHitTestVisible = false,
                    Visibility = Visibility.Collapsed
                };
                pickCanvas.Children.Add(cross);

                var liveText = new TextBlock
                {
                    FontSize = 12,
                    Foreground = UiBrush.Get("MintBrush"),
                    IsHitTestVisible = false
                };
                pickCanvas.Children.Add(liveText);

                pickCanvas.SizeChanged += (_, __) => { LayoutCanvas(); };
                void LayoutCanvas()
                {
                    // 图片按 Uniform 显示在 canvas 内，居中
                    double cw = pickCanvas.ActualWidth, ch = pickCanvas.ActualHeight;
                    if (cw <= 0 || ch <= 0) return;
                    double s = Math.Min(cw / srcW, ch / srcH);
                    double dw = srcW * s, dh = srcH * s;
                    img.Width = dw; img.Height = dh;
                    System.Windows.Controls.Canvas.SetLeft(img, (cw - dw) / 2.0);
                    System.Windows.Controls.Canvas.SetTop(img, (ch - dh) / 2.0);
                }

                pickCanvas.MouseMove += (_, ev) =>
                {
                    var pt = ev.GetPosition(pickCanvas);
                    if (!TryRatio(pt, out double nx, out double ny))
                    { cross.Visibility = Visibility.Collapsed; liveText.Text = ""; return; }
                    cross.Visibility = Visibility.Visible;
                    System.Windows.Controls.Canvas.SetLeft(cross, pt.X - 9);
                    System.Windows.Controls.Canvas.SetTop(cross, pt.Y - 9);
                    int px = (int)Math.Round(nx * tw), py = (int)Math.Round(ny * th);
                    liveText.Text = "(" + px + ", " + py + ")";
                    System.Windows.Controls.Canvas.SetLeft(liveText, pt.X + 14);
                    System.Windows.Controls.Canvas.SetTop(liveText, pt.Y + 10);
                };

                pickCanvas.MouseLeftButtonDown += (_, ev) =>
                {
                    var pt = ev.GetPosition(pickCanvas);
                    if (!TryRatio(pt, out double nx, out double ny)) return;
                    node.SetDouble("pickX", Math.Round(nx, 5));
                    node.SetDouble("pickY", Math.Round(ny, 5));
                    node.Set("x", ((int)Math.Round(nx * tw)).ToString());
                    node.Set("y", ((int)Math.Round(ny * th)).ToString());
                    onPicked?.Invoke();
                    win.Close();   // ★ 点完自动关闭
                };

                bool TryRatio(Point pt, out double nx, out double ny)
                {
                    nx = ny = -1;
                    double cw = pickCanvas.ActualWidth, ch = pickCanvas.ActualHeight;
                    if (cw <= 0 || ch <= 0) return false;
                    double s = Math.Min(cw / srcW, ch / srcH);
                    double dw = srcW * s, dh = srcH * s;
                    double offX = (cw - dw) / 2.0, offY = (ch - dh) / 2.0;
                    if (pt.X < offX || pt.X > offX + dw || pt.Y < offY || pt.Y > offY + dh) return false;
                    nx = (pt.X - offX) / dw;
                    ny = (pt.Y - offY) / dh;
                    return nx >= 0 && nx <= 1 && ny >= 0 && ny <= 1;
                }

                var btnBar = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(12, 8, 12, 10)
                };
                var btnCancel2 = new Button
                {
                    Style = (Style)FindResource("PillButton"),
                    Height = 28, MinWidth = 72, Padding = new Thickness(12, 0, 12, 0),
                    Content = "取消",
                    Background = UiBrush.Get("TextPrimary", 0x22),
                    BorderBrush = UiBrush.Get("TextPrimary", 0x40)
                };
                btnCancel2.Click += (_, __) => win.Close();
                btnBar.Children.Add(btnCancel2);
                DockPanel.SetDock(btnBar, Dock.Bottom);
                root.Children.Add(btnBar);

                root.Children.Add(pickCanvas);
                DockPanel.SetDock(pickCanvas, Dock.Top);
                win.Content = root;
                win.PreviewKeyDown += (_, ev) => { if (ev.Key == Key.Escape) win.Close(); };
                win.Loaded += (_, __) => { LayoutCanvas(); Dispatcher.BeginInvoke(new Action(LayoutCanvas)); };

                win.ShowDialog();
            }
            catch (Exception ex)
            {
                try { win?.Close(); } catch { }
                ThemedMessage.Info(Window.GetWindow(this), "打开选点窗口失败", ex.Message);
            }
        }


        private static string KeyNameOf(Key key, KeyEventArgs ev)
        {
            // 字母 / 数字：优先用**实际字符**，这样 Shift+1 录成 "!"、
            // 小键盘/输入法布局也按用户真按的字符走。
            if (key >= Key.A && key <= Key.Z) return key.ToString();
            if (key >= Key.D0 && key <= Key.D9) return ((char)('0' + (key - Key.D0))).ToString();
            if (key >= Key.NumPad0 && key <= Key.NumPad9) return "NUMPAD" + (key - Key.NumPad0);
            if (key >= Key.F1 && key <= Key.F24) return "F" + (key - Key.F1 + 1);

            return key switch
            {
                Key.Return => "ENTER",
                Key.Escape => "ESC",
                Key.Space => "SPACE",
                Key.Tab => "TAB",
                Key.Back => "BACKSPACE",
                Key.Delete => "DELETE",
                Key.Insert => "INSERT",
                Key.Home => "HOME",
                Key.End => "END",
                Key.PageUp => "PAGEUP",
                Key.PageDown => "PAGEDOWN",
                Key.Up => "UP",
                Key.Down => "DOWN",
                Key.Left => "LEFT",
                Key.Right => "RIGHT",
                Key.OemMinus => "-",
                Key.OemPlus => "=",
                Key.OemComma => ",",
                Key.OemPeriod => ".",
                Key.OemQuestion => "/",
                Key.OemSemicolon => ";",
                Key.OemQuotes => "'",
                Key.OemOpenBrackets => "[",
                Key.OemCloseBrackets => "]",
                Key.OemPipe => "\\",
                Key.OemTilde => "`",
                _ => ""
            };
        }

        /// <summary>把下拉框选中到指定 Tag 值；找不到则选第一项。</summary>
        private static void SelectByTagValue(System.Windows.Controls.ComboBox box, string tag)
        {
            if (box == null) return;
            foreach (var obj in box.Items)
            {
                if (obj is ComboBoxItem it && (it.Tag as string) == tag) { box.SelectedItem = it; return; }
            }
            if (box.Items.Count > 0) box.SelectedIndex = 0;
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        private async void Save_Click(object? sender, RoutedEventArgs e)
        {
            if (!await SaveFlowAsync(showMessage: false)) return;
            _closeWithoutPrompt = true;
            Close();
        }



        private async void DeleteFlow_Click(object sender, RoutedEventArgs e)
        {
            if (!ThemedMessage.Confirm(this, "确认", "确定删除整个流程「" + _flow.DisplayName + "」？")) return;

            if (_saving) return;
            _saving = true;
            IsEnabled = false;
            try
            {
                if (_hasSavedFlow && !await FlowRunner.SaveEditAsync(_cfg, _flow.Id, [], () =>
                {
                    if (CurrentSavedFlow() is not { } live || FlowEdits.DefinitionOf(live) != _treeSavedLiveRevision)
                        throw new InvalidOperationException("流程已变化，请重新打开后确认删除。");
                    _cfg.Automations.Remove(live);
                })) throw new InvalidOperationException("流程正在执行，完成后可以删除。");
            }
            catch (Exception ex) { ThemedMessage.Info(this, "无法删除", ex.Message); return; }
            finally { _saving = false; IsEnabled = true; }
            _closeWithoutPrompt = true;
            Close();
        }

        private async void RunNow_Click(object sender, RoutedEventArgs e)
        {
            if (_mergeDraft?.Joint == true) return;
            AutomationFlow? running = null;
            try
            {
                if (ProtectUnsavedNaturalDraft) return;
                if (_treeRemoved.Count > 0 || _treeRemarksChanged)
                {
                    ThemedMessage.Info(this, "请先保存", "工作树的更改仍在草稿中。请显式保存或撤销，立即运行不会替你保存。");
                    return;
                }
                // 立即运行与关闭共用同一个保存事务，避免新流程未入库。
                if (!await SaveFlowAsync(showMessage: false)) return;

                var live = CurrentSavedFlow();
                if (live == null) return;
                var sessions = await SessionService.QueryAsync();
                var user = _cfg.Accounts.FirstOrDefault(account => account.Id == live.AccountId)?.UserName ?? "";
                var s = SessionService.Find(sessions, user);
                int sid = s?.Id ?? 0; // 无会话的触点也能判断；真正需要会话的 OUT 会报告明确错误。

                LogBus.Info("手动运行流程：" + live.DisplayName);
                running = live;
                FlowRunner.RunResult result;
                try
                {
                    result = await FlowRunner.RunAsync(live, sid, _cfg, manual: true, bringToForeground: true);
                }
                finally
                {
                    try
                    {
                        SyncDraftRuntime();
                        Canvas.Redraw();
                        RefreshDailyState();
                    }
                    catch (Exception refreshError)
                    {
                        App.AppendErrorLog("FlowEditorRefreshAfterRun", refreshError);
                    }
                }

                FlowResult.Report(live, result);
            }
            catch (Exception ex)
            {
                if (running != null) FlowResult.ReportError(running, ex);
                else if (ex is OperationCanceledException) ThemedMessage.Info(this, "提示", "运行已取消");
                else ThemedMessage.Info(this, "提示", "运行失败：" + ex.Message);
            }
        }
    }
}
