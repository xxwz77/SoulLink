using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SoulLink.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views
{
    public partial class ConsolePage
    {
        // ═══════════════════════════════════════════════════════════════════
        //  多画面（Tile）容器
        //
        //  ★ 核心约束（0x119 事故结论）：
        //    同一进程里的 ActiveX 绝不能在容器之间反复重挂。
        //    所以这里**只创建一次**控件并放进固定的 Tile，
        //    之后切标签 / 切布局 / 滚动，全部只改 Tile 的尺寸与可见性，
        //    永远不 Children.Clear() + Children.Add()。
        //
        //  ★ 缩放模式在连接时就已确定（SmartSizing / DesktopWidth），
        //    切换布局**不会**改变远端分辨率，也不会重新协商。
        //    只有「跟随窗口」模式在单画面下才按视口改远端分辨率，且已做防抖+串行。
        // ═══════════════════════════════════════════════════════════════════

        /// <summary>一个画面格子：宿主 Border + 里面的 RdpConsole。</summary>
        private sealed class Tile
        {
            public UserRow Row = null!;
            public Border Shell = null!;
            public Border Chrome = null!;
            public Border Header = null!;
            public TextBlock Title = null!;
            public System.Windows.Shapes.Ellipse StatusDot = null!;
            public WrapPanel HeaderCommands = null!;
            public Button ScaleButton = null!;
            public RdpConsole Console = null!;
            public RdpAspectViewport AspectViewport = null!;
            public int DesktopAspectGeneration = -1;
            public (int Width, int Height) DesktopPixels;
            public double DesktopAspect => DesktopPixels.Height > 0 ? (double)DesktopPixels.Width / DesktopPixels.Height : 0;
        }

        /// <summary>
        /// 画面区的尺寸基准（= 可滚动视口本身，不是 Canvas）。
        /// 保留这个属性名是为了让旧代码里的 "挂载/测量/锚定" 判断继续成立：
        /// 语义从「把控件放进这个容器」变成「测量/锚定到该视口」。
        /// </summary>
        private ScrollViewer ViewportHost => ViewportScroll;

        private readonly List<Tile> _tiles = new List<Tile>();
        private Tile? _focusTile;
        private bool _layoutDirty = true;

        private ConsoleLayoutMode CurrentLayoutMode
        {
            get
            {
                int m = App.Config.Settings.RdpLayoutMode;
                return m switch
                {
                    1 => ConsoleLayoutMode.TwoColumn,
                    2 => ConsoleLayoutMode.Grid,
                    3 => ConsoleLayoutMode.OneColumn,
                    _ => ConsoleLayoutMode.Single
                };
            }
        }

        // ── 构建 ─────────────────────────────────────────────────────────

        /// <summary>
        /// 查找或创建该用户的 Tile。已存在就直接返回，**不会重建控件**。
        /// </summary>
        private Tile EnsureTile(UserRow row)
        {
            var existing = _tiles.FirstOrDefault(t => ReferenceEquals(t.Row, row));
            if (existing != null) return existing;

            var console = row.Console ?? throw new InvalidOperationException("Console 未初始化");

            // 外框：负责间距、圆角、焦点高亮
            var chrome = new Border
            {
                BorderThickness = new Thickness(1),
                ClipToBounds = true
            };
            chrome.SetResourceReference(Border.BorderBrushProperty, "StrokeSoft");
            chrome.SetResourceReference(Border.BackgroundProperty, "WindowBackground");

            // ★ 标题必须是「画面之外」的一行：
            //   RDP 控件是 WindowsFormsHost（独立 HWND），WPF 画不出它上面 ——
            //   任何叠在画面上的 WPF 文字都会被 RDP 的原生窗口盖住（airspace）。
            //   所以标题做成上方独立的 Auto 行，单画面时高度归零。
            var title = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(row.Account.UserName) || row.Account.UserName == row.Account.Caption
                    ? row.Account.Caption : $"{row.Account.UserName} · {row.Account.Caption}",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(7, 2, 8, 2),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                TextTrimming=TextTrimming.CharacterEllipsis
            };

            var headerCommands=new WrapPanel {HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Center};
            var scaleButton=new Button {Padding=new Thickness(7,2,7,2),Margin=new Thickness(2,2,4,2),
                Visibility=Visibility.Collapsed,ToolTip="保存此账号的 Windows RDP 缩放方式，下次连接时生效"};
            scaleButton.SetResourceReference(StyleProperty,"GhostButton");
            headerCommands.Children.Add(scaleButton);
            headerCommands.MouseRightButtonUp+=(_,e)=>e.Handled=true;
            var headerLayout=new DockPanel();
            DockPanel.SetDock(headerCommands,Dock.Right);
            headerLayout.Children.Add(headerCommands);
            var statusDot = new System.Windows.Shapes.Ellipse
            {
                Width = 6, Height = 6, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center
            };
            headerLayout.Children.Add(statusDot);
            headerLayout.Children.Add(title);

            var header = new Border
            {
                Cursor = Cursors.Hand,
                Child = headerLayout,
                Visibility = Visibility.Collapsed,
                MinHeight = 23
            };
            header.SizeChanged+=(_,e)=>headerCommands.MaxWidth=Math.Max(0,e.NewSize.Width-32);

            var stack = new Grid();
            var aspectViewport = new RdpAspectViewport { Child = console };
            stack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            stack.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetRow(header, 0);
            Grid.SetRow(aspectViewport, 1);
            stack.Children.Add(header);
            stack.Children.Add(aspectViewport);
            chrome.Child = stack;

            // 点击格子 = 把焦点切到这个画面（不是切标签），并请求接管键鼠。
            //
            // ★ 这条路径现在是保护层唯一的解锁入口：
            //   RDP 宿主窗口被 EnableWindow(FALSE) 之后，鼠标消息在系统层面
            //   就不再投递给它，而是落到这层 Border 上。
            // A locked native host sends its first click to the WPF tile instead of SDL.
            chrome.PreviewMouseDown += (_, e) =>
            {
                if (!console.UsesFreeRdp || !console.IsVisible) return;
                var point = e.GetPosition(console);
                if (point.X >= 0 && point.Y >= 0 && point.X < console.ActualWidth && point.Y < console.ActualHeight)
                    console.NotifyFreeRdpViewportClick();
            };
            chrome.MouseLeftButtonUp += (_, e) =>
            {
                // 点击格子 = 一次完成「切焦点 + 解锁」。
                //
                // ★★ 这段代码的顺序经过多次实测才定下来，改动前请先读这里 ★★
                //
                //   一次点击必须同时做到两件事：
                //     ① 焦点切到被点的格子（紫框过去）
                //     ② 全部画面解锁（可以操作）
                //   中间不能有任何"还要再点一下"的中间态。
                //
                //   坑（都踩过）：
                //   · 先 SetFocus 再解锁 → SetFocus 内部 UpdateShield 又锁回去，要点两下；
                //   · 只解开被点的那格 → 其余格子还锁着，切过去点不动；
                //   · RequestTakeover 里再回调 OnShieldClicked 切焦点 → 与这里重复，互相打架。
                //
                //   所以这里的顺序固定为：
                //     置锁存(已接管) → 解锁全部 → 切焦点（此时已解锁，UpdateShield 不会再锁）
                //   并且 OnShieldClicked 不再负责切焦点，避免两条路径重复。
                EnterTakeover(row);

                e.Handled = true;
            };
            chrome.MouseRightButtonUp += (_, e) =>
            {
                // 右键：把该画面单独显示（单画面模式）
                SetFocus(row, reason: "tile-rightclick");
                if (CurrentLayoutMode != ConsoleLayoutMode.Single)
                {
                    App.Config.Settings.RdpLayoutMode = (int)ConsoleLayoutMode.Single;
                    try { ConfigStore.Save(App.Config); } catch { }
                    ApplyLayout();
                    UpdateTileChrome();
                    UpdateLayoutUi();
                }
                e.Handled = true;
            };

            // ★ 画面本体不参与命中测试：点击由 chrome 捕获，
            //   否则 WindowsFormsHost 会把点击吞掉，无法"点格子换焦点"。
            //   真正接管键鼠仍然只通过保护层（首次点击不透传）。
            console.IsHitTestVisible = false;

            var tile = new Tile
            {
                Row = row,
                Shell = chrome,
                Chrome = chrome,
                Header = header,
                Title = title,
                StatusDot = statusDot,
                HeaderCommands = headerCommands,
                ScaleButton = scaleButton,
                Console = console,
                AspectViewport = aspectViewport
            };
            _tiles.Add(tile);
            BindWindowsTileScale(scaleButton,tile);
            var maskButton = new Button
            {
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(2, 2, 4, 2),
                Visibility = Visibility.Collapsed
            };
            maskButton.SetResourceReference(StyleProperty, "GhostButton");
            tile.HeaderCommands.Children.Add(maskButton);
            BindRemoteMaskButton(maskButton, row, () => UseWindowsTileConnectionCommands(tile));
            AddViewCommand("单独显示", "M2,4 H22 V20 H2 Z", false);
            AddViewCommand("全屏", "M3,9 V3 H9 M15,3 H21 V9 M21,15 V21 H15 M3,15 V21 H9", true);

            void AddViewCommand(string caption, string path, bool fullScreen)
            {
                var glyph = new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse(path), Width = 12, Height = 12, Stretch = Stretch.Uniform,
                    StrokeThickness = 1.15, StrokeLineJoin = PenLineJoin.Round
                };
                glyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextSecondary");
                var button = new Button
                {
                    Content = glyph, ToolTip = caption, Width = 32, Height = 23,
                    MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), Margin = new Thickness(0),
                    Style = (Style)FindResource("DesktopLink")
                };
                System.Windows.Automation.AutomationProperties.SetName(button, row.Account.Caption + " " + caption);
                button.Click += (_, e) =>
                {
                    e.Handled = true;
                    if (!_tiles.Contains(tile) || !ReferenceEquals(row.Console, console)) return;
                    SetFocus(row, reason: "tile-header");
                    if (fullScreen) EnterFullScreen();
                    else SelectLayout(0);
                };
                headerCommands.Children.Add(button);
            }
            TileHost.Children.Add(chrome);
            RememberTileOrder();
            return tile;
        }

        /// <summary>该用户是否已经有 Tile（= 画面已打开过）。</summary>
        private Tile? FindTile(UserRow row)
            => _tiles.FirstOrDefault(t => ReferenceEquals(t.Row, row));

        /// <summary>
        /// 记住画面在流式布局里的顺序（账号 Id 列表）。
        /// 只存顺序，不存坐标 —— 坐标由布局函数现算，避免窗口尺寸变化后失效。
        /// </summary>
        private void RememberTileOrder()
        {
            try
            {
                var order = App.Config.Settings.RdpViewOrder;
                order.Clear();
                foreach (var t in _tiles) order.Add(t.Row.Account.Id);
                ConfigStore.Save(App.Config);
            }
            catch { }
        }

        /// <summary>
        /// 打开画面时恢复上次的顺序：新账号追加到末尾，已有账号保持原位。
        /// </summary>
        private static int OrderIndex(List<string> order, string accountId)
        {
            int i = order.IndexOf(accountId);
            if (i >= 0) return i;
            order.Add(accountId);
            return order.Count - 1;
        }

        /// <summary>
        /// 一次点击完成「接管 + 切焦点」的唯一入口。
        ///
        /// ★ 顺序是固定的，别调换：
        ///   ① 置锁存为"已接管"（后续 UpdateShield 不会再锁回去）
        ///   ② 解锁全部画面（所有格子的宿主窗口恢复可用）
        ///   ③ 切焦点（此时状态已是非锁定，SetFocus 内部的 UpdateShield 不会再上锁）
        /// </summary>
        private void EnterTakeover(UserRow row)
        {
            try
            {
                // ① 先置锁存：这是"用户已接管"的唯一真源。
                _lastTakeoverAt = DateTime.UtcNow;
                SetShieldReleased(true);

                // ② 解锁全部画面（保护层是整个画面区的闸门，不是单格）。
                ApplyShieldToAllTiles(false);

                // ③ 切 WPF 侧的焦点（高亮/标签/_viewing）。
                SetFocus(row, reason: "takeover-click");

                // ④ ★ 把**真实的系统键盘焦点**交给这一格。
                //
                //   只做 ③ 是不够的：A 的原生窗口仍然持有键盘焦点，
                //   而解锁后看门狗会跟随"谁有焦点"，于是又把焦点拉回 A
                //   （用户实测："焦点框回落到 A"）。
                //   必须在解锁之后显式 SetFocus 到被点的这一格，
                //   让 A 的残留焦点真正失效。
                if (row.Console is { UsesFreeRdp: true } freeRdp)
                {
                    var takeover = _lastTakeoverAt;
                    // The WPF mouse-up and layout must finish before the cross-process HWND takes focus.
                    _ = Dispatcher.InvokeAsync(() =>
                    {
                        if (_lastTakeoverAt == takeover && _shieldReleased && ReferenceEquals(row, _viewing)
                            && ReferenceEquals(row.Console, freeRdp) && freeRdp.IsCurrentHotkeySurface
                            && !freeRdp.RdpSurfaceHasFocus)
                            freeRdp.ForceKeyboardFocus();
                    }, System.Windows.Threading.DispatcherPriority.Input);
                }
                else row.Console?.ForceKeyboardFocus();
            }
            catch (Exception ex)
            {
                App.AppendErrorLog("EnterTakeover", ex);
            }
        }

        // ── 焦点 ─────────────────────────────────────────────────────────

        /// <summary>
        /// 把焦点切到某个画面。
        /// 单画面布局下等同于「切标签」，多画面布局下只换焦点格子，布局不动。
        /// </summary>
        private void SetFocus(UserRow row, string reason)
        {
            if (row.Console == null) return;
            var tile = EnsureTile(row);
            if (ReferenceEquals(_focusTile, tile) && ReferenceEquals(_viewing, row)) return;

            _focusTile = tile;
            _viewing = row;
            _showGeneralSettings = false;

            foreach (var t in _tiles)
                t.Console.SetForegroundActive(ReferenceEquals(t, tile));

            // 布局模式决定要不要铺满
            if (CurrentLayoutMode == ConsoleLayoutMode.Single)
            {
                ApplyLayout();
            }
            else
            {
                // 多画面：只更新高亮，不动格子尺寸
                UpdateTileChrome();
                // 让焦点格子尽量滚到可见区域
                ScrollTileIntoView(tile);
            }

            // ★ 切换焦点**不**重新上锁。
            //   保护层现在覆盖整块画布，重新上锁的唯一判据是「光标离开画布范围」
            //   （见 RdpConsole.CanvasScreenRectProvider → WatchPointerCapture）。
            //   在这里无条件 _shieldReleased = false 会让"点一下格子就又被锁住"，
            //   多画面下每换一次焦点都要再点一下，非常难用。
            //   只有"画面本身变了"（还没连上 / 新开的标签）才需要重新挂保护层。
            bool consoleChanged = ReferenceEquals(_shieldWatchedConsole, row.Console) == false;
            _shieldPendingAfterBusy = !(row.Console?.IsConnected ?? false);
            // ★ 只有"画面本身换了"才需要重新上锁（重新登记待保护）。
            //   如果用户刚刚点击接管过这个画面（_shieldReleased = true），
            //   这里再 ArmShieldForNewTab 会把锁存清掉 → 立刻又被锁回去。
            if (consoleChanged || row.Console?.IsConnected != true)
            {
                if (!_shieldReleased) ArmShieldForNewTab(row);
            }

            // ★ 用户已接管时，这里只刷指示灯，**绝不**再调 UpdateShield。
            //   UpdateShield 会按锁存重新判定要不要上锁，而焦点切换发生在
            //   解锁的同一拍里，很容易踩到"刚解锁又被锁回去"。
            //   延时那个 BeginInvoke 尤其危险：它在下一轮消息循环才跑，
            //   那时锁存可能已被别的路径改过（用户实测：紫框切不回去）。
            if (_shieldReleased)
            {
                RefreshInputIndicator();
            }
            else
            {
                UpdateShield();
                Dispatcher.BeginInvoke(new Action(UpdateShield),
                    System.Windows.Threading.DispatcherPriority.Loaded);
            }

            row.Console.EnsureInputRestored();
            RenderTabs();
            Debug("画面焦点 → " + row.Account.Caption + "（" + reason + "）");
        }

        private void ScrollTileIntoView(Tile tile)
        {
            try
            {
                if (ViewportScroll.ScrollableHeight <= 0) return;
                var top = Canvas.GetTop(tile.Chrome);
                var h = tile.Chrome.ActualHeight;
                if (double.IsNaN(top)) return;
                double viewTop = ViewportScroll.VerticalOffset;
                double viewBottom = viewTop + ViewportScroll.ViewportHeight;
                if (top < viewTop) ViewportScroll.ScrollToVerticalOffset(top);
                else if (top + h > viewBottom)
                    ViewportScroll.ScrollToVerticalOffset(top + h - ViewportScroll.ViewportHeight);
            }
            catch { }
        }

        // ── 布局 ─────────────────────────────────────────────────────────

        /// <summary>按当前模式重排所有格子。只改几何与可见性，不增删控件。</summary>
        private bool _applyingLayout;
        private volatile bool _changingFullScreenLayout;
        private System.Windows.Threading.DispatcherOperation? _viewportClipSync;

        private RdpConsole[] BeginFullScreenLayoutChange()
        {
            var consoles = _tiles.Select(tile => tile.Console).OfType<RdpConsole>().ToArray();
            _changingFullScreenLayout = true;
            foreach (var console in consoles) console.BeginFullScreenViewportChange();
            return consoles;
        }

        private void CompleteFullScreenLayoutChange(RdpConsole[] consoles, bool fullScreen)
        {
            try
            {
                // A native state change can deliver SizeChanged synchronously. Consume that
                // size now. WPF's next arrange delivers any later size through the same path.
                OnViewportResized();
            }
            catch (Exception ex) { App.AppendErrorLog("CompleteFullScreenLayoutChange", ex); }
            finally
            {
                _changingFullScreenLayout = false;
                foreach (var console in consoles) console.EndFullScreenViewportChange();
                foreach (var row in _rows) row.Console?.SetFreeRdpHostFullScreen(fullScreen);
            }

            SyncBusyOverlaySize();
            SyncShieldSize();
            Dispatcher.BeginInvoke(new Action(UpdateShield), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void ApplyLayout()
        {
            if (!_initialized) return;
            if (_applyingLayout) return;   // 防止 SizeChanged 回调递归
            _applyingLayout = true;
            try { ApplyLayoutCore(); }
            finally { _applyingLayout = false; }
            NotifyNativeStartupViewportChanged();
        }

        private void ApplyLayoutCore()
        {
            RefreshViewportAspect();
            var mode = _isFullScreen ? ConsoleLayoutMode.Single : CurrentLayoutMode;
            if (_nativeTabs.Count > 0)
            {
                ArrangeSessionTiles(mode);
                return;
            }

            // 单画面：只留焦点格子可见，铺满；但控件仍在树里。
            if (mode == ConsoleLayoutMode.Single)
            {
                // 单画面使用完整视口，并归零上一种布局留下的滚动位置。
                SetViewportScrolling(false);

                double vw = ViewportScroll.ActualWidth;
                double vh = ViewportHostHeight();
                if (vw < 1 || vh < 1) return;

                foreach (var t in _tiles)
                {
                    // ★ 未连接的花面不显示：WindowsFormsHost 一旦可见就会露出
                    //   黑底+转圈的启动画面，并且会盖住所有 WPF 元素。
                    //   连接成功后 ShowViewPageAsync 会重新调用 ApplyLayout。
                    // ★ 判据只能是 IsConnected：Console 已经常驻在 Tile 里，
                    //   它的 WPF IsVisible 会随父级可见性一起变，用来判断是循环的。
                    bool on = ReferenceEquals(t, _focusTile) && t.Console?.IsConnected == true;
                    t.Chrome.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                    if (on)
                    {
                        Canvas.SetLeft(t.Chrome, 0);
                        Canvas.SetTop(t.Chrome, 0);
                        t.Chrome.Width = vw;
                        t.Chrome.Height = vh;
                    }
                    t.Header.Visibility = Visibility.Collapsed;
                }
                TileHost.Width = vw;
                TileHost.Height = vh;
                // （滚动条已在本分支开头禁用，这里不再重复设置）

                _layoutDirty = false;
                SyncNativeVisibility();
                return;
            }

            int w = (int)Math.Round(ViewportScroll.ActualWidth);
            int h = (int)Math.Round(ViewportHostHeight());
            if (w < 1 || h < 1) return;

            // ★ 只给"能显示的画面"分配格子。
            //   未连接的画面如果也占位，会出现一块黑底板，看起来像加载失败。
            var ordered = OrderedTiles();
            var shown = ordered.Where(t => t.Console?.IsConnected == true).ToList();
            // 只在"有画面被隐藏"时记一条，避免每次布局都刷日志
            if (shown.Count != _tiles.Count)
                Debug("布局：可见 " + shown.Count + "/" + _tiles.Count + "（未连接的画面不占格子）");
            var hidden = ordered.Where(t => t.Console?.IsConnected != true).ToList();
            foreach (var t in hidden) t.Chrome.Visibility = Visibility.Collapsed;

            if (shown.Count == 0)
            {
                TileHost.Width = w;
                TileHost.Height = h;
                SetViewportScrolling(false);
                UpdateTileChrome();
                _layoutDirty = false;
                SyncNativeVisibility();
                return;
            }

            bool scroll;
            ViewLayoutResult result;
            if (UseTiledAspect && shown.Any(tile => tile.DesktopAspect > 0))
            {
                var dpi = VisualTreeHelper.GetDpi(ViewportScroll);
                var sources = shown.Select(tile =>
                {
                    tile.Header.Visibility = Visibility.Visible;
                    tile.Header.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    var border = tile.Chrome.BorderThickness;
                    return new ViewLayout.TileAspect(tile.DesktopAspect * dpi.DpiScaleY / dpi.DpiScaleX,
                        border.Left + border.Right, border.Top + border.Bottom + tile.Header.DesiredSize.Height);
                }).ToArray();
                result = ViewLayout.ComputeAspectLocked(w, h, mode, sources);
                scroll = result.NeedsScroll;
                if (scroll)
                {
                    // Reserve the scrollbar from the original viewport once. The narrower
                    // calculation can cross the height threshold without causing a toggle loop.
                    w = WidthWithViewportScrollbar(w);
                    result = ViewLayout.ComputeAspectLocked(w, h, mode, sources);
                }
            }
            else
            {
                result = ViewLayout.Compute(w, h, mode, shown.Count);
                scroll = result.NeedsScroll;
                if (scroll)
                {
                    w = WidthWithViewportScrollbar(w);
                    result = ViewLayout.Compute(w, h, mode, shown.Count);
                }
            }

            for (int i = 0; i < shown.Count; i++)
            {
                var t = shown[i];
                var r = result.Tiles[i];
                t.Chrome.Visibility = Visibility.Visible;
                Canvas.SetLeft(t.Chrome, r.X);
                Canvas.SetTop(t.Chrome, r.Y);
                t.Chrome.Width = r.Width;
                t.Chrome.Height = r.Height;
                t.Header.Visibility = Visibility.Visible;
            }

            TileHost.Width = w;
            TileHost.Height = Math.Max(h, result.ContentHeight);
            SetViewportScrolling(scroll);

            UpdateTileChrome();
            _layoutDirty = false;

            // ★ 布局算完后，把"该显示的"原生窗口显式打开。
            //   WPF 的 Visibility 管不到 WindowsFormsHost 的独立 HWND，
            //   显式同步一次，切页/最小化恢复/布局切换都不会留下隐藏的窗口。
            SyncNativeVisibility();
        }

        private void ArrangeSessionTiles(ConsoleLayoutMode mode)
        {
            var visible = new List<(UserRow Row, FrameworkElement Element, double Aspect, double Header)>();
            bool single = mode == ConsoleLayoutMode.Single;
            bool Show(UserRow row) => _openedIds.Contains(row.Account.Id) && (!single || ReferenceEquals(row, _viewing));
            foreach (var tile in _tiles)
            {
                bool show = !HasNativeTab(tile.Row) && tile.Console.IsConnected && Show(tile.Row);
                tile.Chrome.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                tile.Header.Visibility = !single && show ? Visibility.Visible : Visibility.Collapsed;
                if (show)
                {
                    tile.Header.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    visible.Add((tile.Row, tile.Chrome, tile.DesktopAspect, tile.Header.DesiredSize.Height));
                }
            }
            foreach (var tab in _nativeTabs.Values)
            {
                bool show = OwnsNativeTab(tab) && Show(tab.Row);
                tab.Surface.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                if (!show) continue;
                if (tab.Surface.Tag is NativeRdpViewportBinding binding &&
                    tab.Live?.ApplyGpuViewportFit(binding.Preferences()) is { } raster) tab.Raster = raster;
                double ratio = tab.Raster is { } size ? (double)size.Width / size.Height : ViewLayout.Aspect;
                visible.Add((tab.Row, tab.Surface, ratio, 0));
            }
            var order = App.Config.Settings.RdpViewOrder;
            var sorted = visible.OrderBy(v => order.IndexOf(v.Row.Account.Id) is int n && n >= 0 ? n : int.MaxValue).ToArray();
            int w = Math.Max(1,(int)Math.Round(ViewportScroll.ActualWidth));
            int h = Math.Max(1,(int)Math.Round(ViewportHostHeight()));
            var aspects = sorted.Select(v => new ViewLayout.TileAspect(v.Aspect, 0, v.Header)).ToArray();
            // For a single row, let each viewport fit its pixels inside the full cell.
            // Pre-fitting the outer tile subtracts the connection bar from a picture
            // that was already fitted, shrinking it a second time.
            ViewLayoutResult Measure(int width) => mode == ConsoleLayoutMode.TwoColumn &&
                (sorted.Length == 1 || sorted.Length == 2 && width >= 480)
                ? ViewLayout.Compute(width, h, ConsoleLayoutMode.Grid, sorted.Length)
                : !single && ViewportAspectRequested && sorted.Length > 0
                ? ViewLayout.ComputeAspectLocked(width,h,mode,aspects)
                : ViewLayout.Compute(width,h,mode,sorted.Length);
            var layout = Measure(w);
            bool scroll = !single && layout.NeedsScroll;
            if (scroll)
            {
                w = WidthWithViewportScrollbar(w);
                layout = Measure(w);
            }
            SetViewportScrolling(scroll);
            for (int i=0;i<sorted.Length;i++)
            {
                var element=sorted[i].Element;
                var rect=layout.Tiles[i];
                Canvas.SetLeft(element,rect.X);
                Canvas.SetTop(element,rect.Y);
                element.Width=rect.Width;
                element.Height=rect.Height;
            }
            TileHost.Width=w;
            TileHost.Height=Math.Max(h,layout.ContentHeight);
            UpdateTileChrome();
            _layoutDirty=false;
            SyncNativeVisibility();
        }

        private void SetViewportScrolling(bool enabled)
        {
            ViewportScroll.VerticalScrollBarVisibility = enabled ? ScrollBarVisibility.Visible : ScrollBarVisibility.Disabled;
            if (!enabled && ViewportScroll.VerticalOffset != 0) ViewportScroll.ScrollToTop();
        }

        private int WidthWithViewportScrollbar(int width)
        {
            var bar = ViewportScroll.Template?.FindName("PART_VerticalScrollBar", ViewportScroll) as System.Windows.Controls.Primitives.ScrollBar;
            double scrollbarWidth = bar == null ? SystemParameters.VerticalScrollBarWidth :
                double.IsFinite(bar.Width) ? bar.Width : Math.Max(bar.ActualWidth, bar.MinWidth);
            return Math.Max(1, width - (int)Math.Ceiling(scrollbarWidth));
        }

        private void QueueRdpViewportClipSync()
        {
            if (_viewportClipSync != null || _pageHidden || !ViewPage.IsVisible) return;
            // Width, offsets and HWND positions are committed during layout. Read those
            // values together after both the tile and its inner scroller have arranged.
            _viewportClipSync = Dispatcher.InvokeAsync(() =>
            {
                _viewportClipSync = null;
                SyncRdpViewportClips();
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void SyncRdpViewportClips()
        {
            if (_pageHidden || !ViewPage.IsVisible) return;
            var viewport = ViewportScroll.Template?.FindName("PART_ScrollContentPresenter", ViewportScroll)
                as ScrollContentPresenter ?? (FrameworkElement)OverlayAnchor;
            foreach (var tile in _tiles)
                if (tile.Chrome.IsVisible) tile.Console?.UpdateViewportClip(viewport);
            foreach(var tab in _nativeTabs.Values)
                if(tab.Surface.IsVisible)tab.Live?.RefreshWindowClip();
        }

        /// <summary>按当前可见性显式同步每个画面的原生窗口。</summary>
        private void SyncNativeVisibility()
        {
            if (_pageHidden) return;
            if (!IsVisible) return;   // 本页整体不可见时由 SetHiddenForPageSwitch 负责
            Window? win;
            try
            {
                win = Window.GetWindow(this);
                if (win != null && win.WindowState == WindowState.Minimized) return;
            }
            catch { return; }

            // 新显示的格子在移回原位前就必须继承画布的保护状态。
            if (!_isFullScreen && !_changingFullScreenLayout) UpdateShield();
            QueueRdpViewportClipSync();

            bool visibleNow = false;
            foreach (var t in _tiles)
            {
                try
                {
                    bool show = t.Chrome.IsVisible;
                    if (show) visibleNow = true;
                    t.Console?.SetNativeVisible(show);
                }
                catch { }
            }

            // ★ 自检：本页可见、有画面应显示，但实际操作完成后仍有原生窗口不可见，
            //   说明位置没恢复（通常是宿主被移到屏幕外后坐标算错）。再补一次。
            if (visibleNow)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (_pageHidden || !ViewPage.IsVisible || win?.WindowState == WindowState.Minimized) return;
                        if (!_isFullScreen && !_changingFullScreenLayout) UpdateShield();
                        foreach (var t in _tiles)
                        {
                            if (!t.Chrome.IsVisible) continue;
                            t.Console?.SetNativeVisible(true);
                        }
                    }
                    catch { }
                }), System.Windows.Threading.DispatcherPriority.Loaded);
            }
        }

        /// <summary>
        /// 格子顺序：跟随 RdpViewOrder（打开顺序 / 标签顺序）。
        /// ★ 焦点不改变格子位置 —— 否则每次点一下就整片重排，
        ///   用户会晕，而且画面会在格子里跳来跳去。
        /// </summary>
        private List<Tile> OrderedTiles()
        {
            var order = App.Config.Settings.RdpViewOrder;
            var list = new List<Tile>(_tiles);
            list.Sort((a, b) =>
            {
                int ia = order.IndexOf(a.Row.Account.Id);
                int ib = order.IndexOf(b.Row.Account.Id);
                if (ia < 0) ia = int.MaxValue;
                if (ib < 0) ib = int.MaxValue;
                return ia.CompareTo(ib);
            });
            return list;
        }

        private void UpdateTileChrome()
        {
            bool multi = CurrentLayoutMode != ConsoleLayoutMode.Single;

            // 锁定态边框：键鼠还没交给 RDP 时，框住 RDP 画布的那个框。
            // 颜色/粗细可在「RDP 通用设置」里改；留空 = 跟主题默认色。
            //
            // ★ 只在锁定态出现，解锁后恢复成普通的焦点/非焦点描边。
            // ★ 画在主窗口内部的 WPF Border 上，不是独立分层窗口，
            //   所以不会像旧的半透明覆盖层那样把 RDP 画面压成黑色。
            // ★ 默认色必须与焦点边框（主题紫 #7C5CFF）明显区分：
            //   两者一样的话，锁定态看起来就像"只是焦点高亮"，
            //   用户会误判成保护层没生效（实测踩过）。
            var (lockColor, lockThickness) = RdpInputProtectionAppearance.Read(App.Config.Settings);

            foreach (var t in _tiles)
            {
                bool focus = ReferenceEquals(t, _focusTile);
                if (t.Chrome == null) continue;

                // ★ 锁定框画在**每一个**锁定的格子上（不是只画焦点格）。
                //   用户实测：多画面只框住一格，会误以为"只有这格被保护"，
                //   而且焦点一换框就跟着跑，看起来像焦点边框。
                bool locked = t.Console?.ShieldLocked ?? false;

                if (locked && lockThickness > 0)
                {
                    t.Chrome.BorderBrush = new SolidColorBrush(lockColor);
                    t.Chrome.BorderThickness = new Thickness(lockThickness);
                }
                else
                {
                    t.Chrome.BorderBrush = focus ? UiBrush.Get("DesktopAccent", 0xAA) : UiBrush.Get("StrokeSoft");
                    t.Chrome.BorderThickness = new Thickness(focus && multi ? 2 : 1);
                }
                t.Header.SetResourceReference(Border.BackgroundProperty, focus ? "DesktopSelection" : "DesktopPanel");
                t.Title.SetResourceReference(TextBlock.ForegroundProperty, focus ? "DesktopAccent" : "TextPrimary");
                if (t.Row.ChipDot is { } source)
                {
                    if (t.StatusDot.Tag != source)
                    {
                        t.StatusDot.Tag = source;
                        t.StatusDot.SetBinding(System.Windows.Shapes.Shape.FillProperty,
                            new System.Windows.Data.Binding(nameof(TextBlock.Foreground)) { Source = source });
                    }
                }
                else t.StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
                    t.Console?.IsConnected == true ? "MintBrush" : "TextSecondary");
                t.Header.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
            }
            RefreshNativePresentationToolbar();
            RefreshRemoteMaskToolbar();
            RefreshViewportAspect();
        }

        /// <summary>
        /// 计算布局用的宽度：多画面模式**总是预留滚动条宽度**。
        ///
        /// ★ 必须这样，否则会出现死循环：
        ///   内容超高 → 出现竖滚动条 → 可用宽变窄 → 格子变矮 → 内容不再超高
        ///   → 滚动条消失 → 可用宽变宽 → 又超高 …… 画面会不停闪。
        ///   预留之后同一尺寸永远算出同一结果，一次收敛。
        /// </summary>
        /// <summary>
        /// 保护层 / 连接动画的锚点：**画面外框的内边**，不是 ScrollViewer。
        ///
        /// ★ 为什么不能用 ScrollViewer 当锚点（实测漂移）：
        ///   ScrollViewer.ActualWidth 含滚动条宽度，而 PointToScreen 取的是它的左上角；
        ///   两者一混用，保护层就会比外框宽出「滚动条 + 边框」，显示成跑到窗口外面。
        ///   用一个尺寸由外框内边决定的 Grid 当锚点，几何永远一致。
        /// </summary>
        private FrameworkElement OverlayAnchor =>
            (FrameworkElement?)OverlayAnchorLayer ?? (FrameworkElement)ViewportScroll;

        /// <summary>
        /// 整块画面区（画布）的屏幕矩形，物理像素。
        /// 用它作为「移出范围才重新上锁」的判据。
        /// </summary>
        private (int left, int top, int width, int height)? CanvasScreenRect()
        {
            try
            {
                var anchor = OverlayAnchor;
                if (anchor == null || !anchor.IsVisible) return null;
                if (anchor.ActualWidth < 4 || anchor.ActualHeight < 4) return null;

                var win = Window.GetWindow(this);
                if (win == null || win.WindowState == WindowState.Minimized) return null;

                var tl = anchor.PointToScreen(new Point(0, 0));
                var br = anchor.PointToScreen(new Point(anchor.ActualWidth, anchor.ActualHeight));
                int left = (int)Math.Round(tl.X);
                int top = (int)Math.Round(tl.Y);
                int w = (int)Math.Round(br.X - tl.X);
                int h = (int)Math.Round(br.Y - tl.Y);
                if (left < -20000 || top < -20000 || w < 4 || h < 4) return null;
                return (left, top, w, h);
            }
            catch { return null; }
        }

        /// <summary>某用户画面格子的屏幕矩形（物理像素）。格子是纯 WPF 元素，从不会被移出屏幕。</summary>
        private (int left, int top, int width, int height)? TileScreenRect(UserRow row)
        {
            try
            {
                var tile = FindTile(row);
                if (tile == null) return null;
                var el = tile.Chrome;
                if (el == null || !el.IsVisible) return null;
                if (el.ActualWidth < 4 || el.ActualHeight < 4) return null;

                var win = Window.GetWindow(this);
                if (win == null || win.WindowState == WindowState.Minimized) return null;

                var tl = el.PointToScreen(new Point(0, 0));
                var br = el.PointToScreen(new Point(el.ActualWidth, el.ActualHeight));
                int left = (int)Math.Round(tl.X);
                int top = (int)Math.Round(tl.Y);
                int w = (int)Math.Round(br.X - tl.X);
                int h = (int)Math.Round(br.Y - tl.Y);
                if (left < -20000 || top < -20000 || w < 4 || h < 4) return null;
                return (left, top, w, h);
            }
            catch { return null; }
        }

        private double OverlayAnchorWidth()
            => Math.Max(1, OverlayAnchor.ActualWidth);

        private double OverlayAnchorHeight()
            => Math.Max(1, OverlayAnchor.ActualHeight);

        private double ViewportHostHeight()
            => Math.Max(1, ViewportScroll.ActualHeight);

        /// <summary>
        /// 视口尺寸变化：多画面要重排，单画面也要跟着铺满。
        ///
        /// ★★ 必须精确去重（照 1Remote 的做法）。★★
        ///
        ///   1Remote 的 AxMsRdpClient09Host.WindowSizeChanged：
        ///       if (nw != _previousWidth || nh != _previousHeight) { ... 启动 500ms 防抖 ... }
        ///   尺寸没变就**完全不触发**后续重算。
        ///
        ///   SoulLink 原来这里是无条件 ApplyLayout()，而 ApplyLayout 又会改
        ///   TileHost.Width/Height —— 那是 ViewportHost 的子元素，
        ///   尺寸变化会再发一次 SizeChanged，于是「改尺寸 → 回调 → 再改尺寸」形成反馈，
        ///   表现为切标签/切布局时画面持续抖动（用户实测：RDP 互切一直晃、双列也晃）。
        ///
        ///   _applyingLayout 挡不住它：那个标志在同一个调用栈内就复位了，
        ///   而 SizeChanged 是后续消息，早已出栈。
        /// </summary>
        private double _lastViewportW = -1;
        private double _lastViewportH = -1;

        private void OnViewportResized()
        {
            if (!_initialized) return;

            double w = ViewportScroll.ActualWidth;
            double h = ViewportScroll.ActualHeight;

            // 尺寸没变就别重排（这是打破反馈环的关键一步）
            if (Math.Abs(w - _lastViewportW) < 0.5 && Math.Abs(h - _lastViewportH) < 0.5) return;
            _lastViewportW = w;
            _lastViewportH = h;

            _layoutDirty = true;
            ApplyLayout();
        }

        // ── 整页隐藏 / 恢复（切到别的导航页时）─────────────────────────────

        /// <summary>本页当前是否被导航切走（隐藏态）。</summary>
        private bool _pageHidden;
        private DateTime _pageHiddenAt;

        /// <summary>
        /// 切走后把每个画面的**原生窗口**藏起来，切回来再恢复。
        ///
        /// ★ 这是必须的：RdpConsole 内部是 WindowsFormsHost，是独立 HWND，
        ///   WPF 的 Visibility.Collapsed 管不到它。不显式 SW_HIDE，RDP 就会
        ///   一直浮在最上层，盖住左侧导航和其它页面（用户实测过）。
        ///
        /// ★ 这里绝不摘控件、绝不 Dispose：ActiveX 和连接全程保留，
        ///   避免"ActiveX 在容器之间反复进出"（0x119 的高风险形态）。
        /// </summary>
        private void SetHiddenForPageSwitch(bool hidden)
        {
            // ★ 幂等：最小化与"页面不可见"会同时触发，重复执行没有意义，
            //   而且会造成隐藏/恢复互相打断（实测表现为画面偶尔全空）。
            if (_pageHidden == hidden && _initialized) { SyncNativeVisibility(); return; }

            _pageHidden = hidden;
            if (hidden) { _pageHiddenAt = DateTime.UtcNow; }
            if (!_initialized) { SyncNativeVisibility(); return; }

            if (!hidden)
            {
                ApplyLayout();
                return;
            }

            foreach (var t in _tiles)
            {
                try
                {
                    t.Chrome.Visibility = Visibility.Collapsed;
                    t.Console?.SetNativeVisible(false);
                }
                catch { }
            }
            UpdateShield();
        }

        // ── 移除 ─────────────────────────────────────────────────────────

        private void RemoveTile(UserRow row)
        {
            var tile = FindTile(row);
            if (tile == null) return;

            try { TileHost.Children.Remove(tile.Shell); } catch { }
            _tiles.Remove(tile);
            RememberTileOrder();

            if (ReferenceEquals(_focusTile, tile))
            {
                _focusTile = _tiles.Count > 0 ? _tiles[0] : null;
                _viewing = _focusTile?.Row;
                if (_focusTile != null)
                {
                    foreach (var t in _tiles)
                        t.Console.SetForegroundActive(ReferenceEquals(t, _focusTile));
                }
            }
            ApplyLayout();
            UpdateTileChrome();
        }

        /// <summary>布局菜单：点开选择具体排列方式（不再循环点击）。</summary>
        private void BtnLayout_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (BtnLayout.ContextMenu == null) return;
                BtnLayout.ContextMenu.PlacementTarget = sender as System.Windows.UIElement ?? BtnLayout;
                BtnLayout.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
                BtnLayout.ContextMenu.IsOpen = true;
            }
            catch { }
        }

        private void BtnMoreViewActions_Click(object sender, RoutedEventArgs e)
        {
            MoreViewActionsMenu.PlacementTarget = BtnMoreViewActions;
            MoreViewActionsMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            MoreViewActionsMenu.IsOpen = true;
            Dispatcher.InvokeAsync(() =>
            {
                if (!MoreViewActionsMenu.IsOpen) return;
                System.Windows.Input.FocusManager.SetFocusedElement(MoreViewActionsMenu, MoreViewRedeploy);
                MoreViewRedeploy.Focus();
            }, System.Windows.Threading.DispatcherPriority.Input);
        }

        /// <summary>菜单项点击：直接切到目标模式。</summary>
        private void LayoutMenu_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not System.Windows.Controls.MenuItem mi) return;
            if (mi.Tag is not string tag || !int.TryParse(tag, out int mode)) return;

            SelectLayout(mode);
        }

        internal void SelectLayout(int mode)
        {
            var next = mode switch
            {
                1 => ConsoleLayoutMode.TwoColumn,
                2 => ConsoleLayoutMode.Grid,
                3 => ConsoleLayoutMode.OneColumn,
                _ => ConsoleLayoutMode.Single
            };
            if (next == CurrentLayoutMode) return;

            App.Config.Settings.RdpLayoutMode = (int)next;
            try { ConfigStore.Save(App.Config); } catch { }

            if (next == ConsoleLayoutMode.Single && _focusTile == null && _tiles.Count > 0)
                _focusTile = _tiles[0];

            SetShieldReleased(false);
            ApplyLayout();
            UpdateTileChrome();
            UpdateLayoutUi();
            Debug("画面布局 → " + next);
        }

        private void UpdateLayoutUi()
        {
            if (LayoutLabel == null) return;
            MainWindowRef?.HighlightRdpLayout((int)CurrentLayoutMode);
            RefreshViewportAspect();
            switch (CurrentLayoutMode)
            {
                case ConsoleLayoutMode.OneColumn:
                    LayoutLabel.Text = "单列";
                    LayoutGlyph.Text = "\uE76F";
                    break;
                case ConsoleLayoutMode.TwoColumn:
                    LayoutLabel.Text = "双列";
                    LayoutGlyph.Text = "\uE8A9";
                    break;
                case ConsoleLayoutMode.Grid:
                    LayoutLabel.Text = "网格";
                    LayoutGlyph.Text = "\uF0E2";
                    break;
                default:
                    LayoutLabel.Text = "单个";
                    LayoutGlyph.Text = "\uE7F4";
                    break;
            }

            // 菜单里给当前模式打勾
            try
            {
                if (MenuLayoutSingle != null) MenuLayoutSingle.IsChecked = CurrentLayoutMode == ConsoleLayoutMode.Single;
                if (MenuLayoutOne != null) MenuLayoutOne.IsChecked = CurrentLayoutMode == ConsoleLayoutMode.OneColumn;
                if (MenuLayoutTwo != null) MenuLayoutTwo.IsChecked = CurrentLayoutMode == ConsoleLayoutMode.TwoColumn;
                if (MenuLayoutGrid != null) MenuLayoutGrid.IsChecked = CurrentLayoutMode == ConsoleLayoutMode.Grid;
            }
            catch { }
        }
    }
}
