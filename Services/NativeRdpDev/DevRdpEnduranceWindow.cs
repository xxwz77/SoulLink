using System;
using System.ComponentModel;
using System.Threading;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SoulLink.Services;

// Explicit isolated test surface. No production navigation, global reconnect,
// estimated "healthy" state, real password, or window-open automatic start.
internal sealed class DevRdpEnduranceWindow : Window
{
    private readonly Card _a2;
    private readonly Card _a3;
    private readonly DispatcherTimer _updates;
    private long _lastStatus,_lastProcessSample;
    private double _lastCpuMs;
    private readonly TextBlock _processSignals=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,0)};
    private bool _closing,_mayClose,_renderSubscribed;
    private DevA3ColdGate? _cold;
    private readonly CancellationTokenSource _coldLifetime=new();
    private Button? _coldReview,_coldConfirm;
    private TextBlock? _coldStatus;

    internal DevRdpEnduranceWindow(IDevEnduranceRuntime a2Runtime,IDevEnduranceRuntime a3Runtime,TimeProvider? time=null,
        IDevA3ColdScope? coldScope=null)
    {
        var clock=time??TimeProvider.System;
        Title="SoulLink RDP · A2/A3 持续会话试验";
        Width=1100;Height=680;WindowStartupLocation=WindowStartupLocation.CenterScreen;
        var root=new DockPanel(){Margin=new Thickness(16)};
        var info=new TextBlock
        {
            Text="仅连接你已核对并确认的 A2 / A3。每路可独立停止，不会自动重连或注销账号。",

            TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,10)
        };
        DockPanel.SetDock(info,Dock.Top);root.Children.Add(info);
        var grid=new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());grid.ColumnDefinitions.Add(new ColumnDefinition());
        _a2=new Card(EnduranceSlot.A2,a2Runtime,clock);
        _a3=new Card(EnduranceSlot.A3,a3Runtime,clock);
        Grid.SetColumn(_a2.Root,0);grid.Children.Add(_a2.Root);
        Grid.SetColumn(_a3.Root,1);grid.Children.Add(_a3.Root);
        if(coldScope!=null)
        {
            _cold=new(coldScope,_a3.ReadProof,clock);
            var row=new StackPanel(){Orientation=Orientation.Horizontal,Margin=new Thickness(0,8,0,8)};
            _coldReview=new(){Content="核对这次 A3 热身登录",Margin=new Thickness(0,0,7,0)};
            _coldConfirm=new(){Content="确认仅注销已核对的 A3",IsEnabled=false,Margin=new Thickness(0,0,7,0)};
            _coldStatus=new(){VerticalAlignment=VerticalAlignment.Center,Text="独立于普通连接；不会自动注销或冷启动。"};
            row.Children.Add(_coldReview);row.Children.Add(_coldConfirm);row.Children.Add(_coldStatus);
            DockPanel.SetDock(row,Dock.Bottom);root.Children.Add(row);
            _coldReview.Click+=(_,_)=>{
                _coldConfirm.IsEnabled=_cold.ReviewThisWarmConnection();
                _coldStatus.Text=_coldConfirm.IsEnabled?
                    "只限当前明确的 A3 试验登录。注销将关闭该会话内的程序。":"未核实唯一的 A3 热身登录；不会注销。";
            };
            _coldConfirm.Click+=async (_,_)=>{
                _coldConfirm.IsEnabled=false;_coldReview.IsEnabled=false;
                _coldStatus.Text="正在核对并等待 A3 旧登录确实消失……";
                bool oldGone=await _cold.ConfirmAndWaitForOldLoginRemovalAsync(_coldLifetime.Token);
                if(!_closing)_coldStatus.Text=oldGone?
                    "A3 旧登录已消失。另行核对并连接一次以测冷启动。":"未确认安全注销完成；不会重试或连接。";
            };
        }
        DockPanel.SetDock(_processSignals,Dock.Bottom);
        root.Children.Add(_processSignals);
        root.Children.Add(grid);Content=root;
        _updates=new DispatcherTimer(DispatcherPriority.Background,Dispatcher)
            {Interval=TimeSpan.FromMilliseconds(16)};
        _updates.Tick+=OnTick;
        Loaded+=(_,_)=>{UpdateVisibility();_updates.Start();};
        StateChanged+=(_,_)=>UpdateVisibility();
        IsVisibleChanged+=(_,_)=>UpdateVisibility();
        Unloaded+=(_,_)=>{_updates.Stop();UnsubscribeRendering();};
        Closing+=OnClosing;
        _a2.Refresh();_a3.Refresh();
    }

    private void UpdateVisibility()
    {
        bool visible=IsVisible && WindowState!=WindowState.Minimized;
        _a2.SetVisible(visible);_a3.SetVisible(visible);
        _updates.Interval=TimeSpan.FromMilliseconds(visible?16:250);
    }

    private void OnTick(object? _,EventArgs e)
    {
        if(_closing) return;
        bool mayPaint=IsVisible && WindowState!=WindowState.Minimized;
        long now=Environment.TickCount64;
        bool status=now-_lastStatus>=200;
        if(status)_lastStatus=now;
        if(now-_lastProcessSample>=1000)SamplePreviewProcess(now);
        _a2.Refresh(mayPaint,status);_a3.Refresh(mayPaint,status);
        if(status && _cold?.Stage==DevA3ColdStage.OldLoginRemoved && _cold.ObserveSeparateColdConnection())
            _coldStatus!.Text="已验证 A3 为新 Windows 登录代次，并呈现了新 WPF 首帧。";
        if(mayPaint && !_renderSubscribed && (_a2.HasPendingPaint || _a3.HasPendingPaint))
        {
            CompositionTarget.Rendering+=OnRendering;
            _renderSubscribed=true;
        }
    }

#if A3_COMPOSED_FIXTURE
    internal DevCopyCounts CopyEvidenceForFixture(EnduranceSlot slot,DevCopyMode mode)=>
        (slot==EnduranceSlot.A2?_a2:_a3).CopyEvidenceForFixture(mode);
    internal void ChangeModeForFixture(EnduranceSlot slot,DevGraphicsMode mode)=>
        (slot==EnduranceSlot.A2?_a2:_a3).ChangeModeForFixture(mode);
    internal EnduranceSnapshot SnapshotForFixture(EnduranceSlot slot)=>
        (slot==EnduranceSlot.A2?_a2:_a3).SnapshotForFixture();
    internal RdpMetricsSnapshot? AppearanceProofForFixture(EnduranceSlot slot)=>
        (slot==EnduranceSlot.A2?_a2:_a3).MetricsForFixture();
#endif
    private void SamplePreviewProcess(long now)
    {
        try
        {
            using var own=Process.GetCurrentProcess();
            double cpu=own.TotalProcessorTime.TotalMilliseconds;
            string normalized=_lastProcessSample==0?"–":$"{100*Math.Max(0,cpu-_lastCpuMs)/(now-_lastProcessSample):0.0}% 单逻辑核";
            var gc=GC.GetGCMemoryInfo();
            string loh=gc.Index>0 && gc.GenerationInfo.Length>3?
                $"{gc.GenerationInfo[3].SizeAfterBytes/1048576.0:0.0} MiB":"未采样";
            _processSignals.Text=$"整个试验进程：私有 {own.PrivateMemorySize64/1048576.0:0.0} MiB，最近 GC 的 LOH {loh}，CPU {normalized}。未采集 GPU；WPF 写入不是 GPU 计数。";
            _lastCpuMs=cpu;_lastProcessSample=now;
        }
        catch(Exception error) when(error is InvalidOperationException or Win32Exception or NotSupportedException){_lastProcessSample=now;}
    }

    private void OnRendering(object? _,EventArgs e)
    {
        if(!_closing && IsVisible && WindowState!=WindowState.Minimized)
        {
            _a2.CompleteDisplayRevision();_a3.CompleteDisplayRevision();
        }
        UnsubscribeRendering();
    }

    private void UnsubscribeRendering()
    {
        if(!_renderSubscribed) return;
        CompositionTarget.Rendering-=OnRendering;
        _renderSubscribed=false;
    }

    private async void OnClosing(object? _,CancelEventArgs e)
    {
        if(_mayClose) return;
        e.Cancel=true;
        if(_closing) return;
        _closing=true;
        try
        {
            _coldLifetime.Cancel();
            _a2.RevokeReview();_a3.RevokeReview();
            var result=await Task.WhenAll(_a2.Stop(),_a3.Stop());
            if(result[0] && result[1])
            {
                _mayClose=true;
                _=Dispatcher.BeginInvoke(new Action(Close));
            }
        }
        finally{_closing=false;}
    }

    // The ordinary main-window host reuses the same Card and exact review/confirm
    // sequence. Merely opening or attaching this element does not review or dial.
    internal sealed class InlineAcceptanceCard : ContentControl,IAsyncDisposable
    {
        private readonly Card _card;
        private readonly DispatcherTimer _updates;
        private readonly Func<bool> _current;
        private NativeRdpViewportBinding? _viewport;
        private bool _paintSubscribed,_closed;
        private long _lastStatus;

        internal InlineAcceptanceCard(EnduranceSlot slot,IDevEnduranceRuntime runtime,Func<bool> current)
        {
            _current=current;
            _card=new(slot,runtime,TimeProvider.System,true);
            Content=_card.Root;
            _card.Refresh();
            _updates=new DispatcherTimer(DispatcherPriority.Background,Dispatcher)
                {Interval=TimeSpan.FromMilliseconds(16)};
            _updates.Tick+=Tick;
            Loaded+=(_,_)=>{
                if(_closed)return;
                _viewport=NativeRdpViewportBinding.FromVisual(this);
                _updates.Start();
            };
            Unloaded+=(_,_)=>{_updates.Stop();UnsubscribePaint();_card.SetVisible(false);};
            IsVisibleChanged+=(_,_)=>{if(!IsVisible){UnsubscribePaint();_card.SetVisible(false);}};
        }

        private bool MayPaint()=>IsVisible && Window.GetWindow(this)?.WindowState!=WindowState.Minimized;
        private void Tick(object? sender,EventArgs args)
        {
            if(_closed)return;
            if(!_current()){_=DisposeAsync();return;}
            bool paint=MayPaint();
            _card.SetVisible(paint);
            _updates.Interval=TimeSpan.FromMilliseconds(paint?16:250);
            long now=Environment.TickCount64;
            bool status=now-_lastStatus>=200;
            if(status)_lastStatus=now;
            _card.Refresh(paint,status);
            if(paint && _viewport is {} display)_card.UpdateNativeViewport(display);
            if(paint && _card.HasPendingPaint && !_paintSubscribed)
            {
                _paintSubscribed=true;
                CompositionTarget.Rendering+=PaintCompleted;
            }
        }

        internal EnduranceSnapshot ReadOfflineFixture()=>_card.ReadProof();
        internal bool HasSurfaceForOfflineFixture()=>_card.HasCompleteSurface;
        internal bool ShowsSurfaceForOfflineFixture()=>_card.ShowsCompleteSurface;
        internal (Stretch Stretch,ScrollBarVisibility Scroll,Size PixelSize)? ViewportForOfflineFixture()=>_card.InspectNativeViewport();

        private void PaintCompleted(object? sender,EventArgs args)
        {
            UnsubscribePaint();
            if(!_closed && _current() && MayPaint())_card.CompleteDisplayRevision();
        }

        private void UnsubscribePaint()
        {
            if(!_paintSubscribed)return;
            _paintSubscribed=false;
            CompositionTarget.Rendering-=PaintCompleted;
        }

        public async ValueTask DisposeAsync()
        {
            if(_closed)return;
            _closed=true;
            _updates.Stop();
            UnsubscribePaint();
            _card.RevokeReview();
            _card.SetVisible(false);
            await _card.Stop();
        }
    }

    private sealed class Card
    {
        internal readonly GroupBox Root;
        private readonly DevEnduranceController _controller;
        private readonly IDevEnduranceReview? _review;
        private readonly IDevEnduranceGeometryStatus? _geometry;
        private readonly EnduranceSlot _slot;
        private readonly bool _compact;
        private readonly Button _reviewButton=new(){Content="核对所选账号",Margin=new Thickness(8,0,0,0)};
        private readonly TextBlock _scope=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,6,0,0)};
        private readonly ComboBox _mode=new(){Margin=new Thickness(8,0,0,0),MinWidth=150,ToolTip="只影响此账号的画面，不重连"};
        private bool _reviewing;
        private long _reviewDisplayGeneration;
        private readonly Button _start=new(){Content="开始此测试连接"};
        private readonly Button _stop=new(){Content="停止此测试连接",Margin=new Thickness(8,0,0,0)};
        private readonly TextBlock _status=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,8)};
        private readonly Image _image=new(){Stretch=Stretch.Uniform};
        private readonly NativeRdpFrameViewport? _nativeViewport;
        private WriteableBitmap? _bitmap;
        private EnduranceFrame? _pendingPaint;
        private ulong _invalidatedOutputCommand;

        internal Card(EnduranceSlot slot,IDevEnduranceRuntime runtime,TimeProvider time,bool compact=false)
        {
            _compact=compact;
            _controller=new(slot,runtime,time);
            _review=runtime as IDevEnduranceReview;
            _geometry=runtime as IDevEnduranceGeometryStatus;
            _slot=slot;
            var pane=new DockPanel(){Margin=new Thickness(8)};
            var buttons=new StackPanel(){Orientation=Orientation.Horizontal};
            buttons.Children.Add(_start);buttons.Children.Add(_stop);
            System.Windows.Automation.AutomationProperties.SetName(_mode,"独立画面模式");
            _mode.ItemsSource=new[]{"正常显示","降采样（最多 4 帧/秒）","本地隐藏，继续解码","请求远端停图"};
            _mode.SelectedIndex=(int)DevGraphicsMode.Normal;
            _mode.SelectionChanged+=(_,_)=>ChangeMode();
            buttons.Children.Add(_mode);
            if(_review!=null)
            {
                buttons.Children.Add(_reviewButton);
                DockPanel.SetDock(_scope,Dock.Top);pane.Children.Insert(0,_scope);
                _reviewButton.Click+=async (_,_)=>await Review();
                _start.Content="确认共享风险，连接一次";
            }
            DockPanel.SetDock(buttons,Dock.Top);pane.Children.Add(buttons);
            DockPanel.SetDock(_status,Dock.Top);pane.Children.Add(_status);
            if(compact){_nativeViewport=new NativeRdpFrameViewport(_image);pane.Children.Add(_nativeViewport);}
            else pane.Children.Add(_image);
            Root=new GroupBox(){Header=slot.ToString(),Content=pane,Margin=new Thickness(4)};
            _start.Click+=(_,_)=>{if(_controller.Start()){_invalidatedOutputCommand=0;ClearView();_scope.Text="";}Refresh();};
            _stop.Click+=async (_,_)=>await Stop();
        }

        internal async Task<bool> Stop()
        {
            _start.IsEnabled=false;_stop.IsEnabled=false;
            var completed=await _controller.StopAsync(TimeSpan.FromSeconds(5));
            if(completed) ClearView();
            Refresh();
            return completed;
        }

#if A3_COMPOSED_FIXTURE
        internal DevCopyCounts CopyEvidenceForFixture(DevCopyMode mode)=>_controller.CopiesFor(mode);
        internal void ChangeModeForFixture(DevGraphicsMode mode)=>_mode.SelectedIndex=(int)mode;
        internal EnduranceSnapshot SnapshotForFixture()=>_controller.Read();
        internal RdpMetricsSnapshot? MetricsForFixture()=>_controller.Read().Metrics;
#endif
        internal bool HasPendingPaint=>_pendingPaint!=null;
        internal bool HasCompleteSurface=>_bitmap!=null;
        internal bool ShowsCompleteSurface=>_bitmap!=null && ReferenceEquals(_image.Source,_bitmap);
        internal (Stretch Stretch,ScrollBarVisibility Scroll,Size PixelSize)? InspectNativeViewport()=>_nativeViewport?.Inspect();

        internal void UpdateNativeViewport(NativeRdpViewportBinding display)
        {
            if(_nativeViewport==null)return;
            int w=_bitmap?.PixelWidth??0,h=_bitmap?.PixelHeight??0;
            _nativeViewport.Apply(display.Preferences(),w,h);
            if(w>0 && h>0)display.ReportRaster(w,h);
        }

        internal EnduranceSnapshot ReadProof()=>_controller.Read();
        internal void RevokeReview()
        {
            ++_reviewDisplayGeneration;
            _review?.RevokeReview();
        }

        private void ChangeMode()
        {
            if(_mode.SelectedIndex<0 || !_controller.SetGraphicsMode((DevGraphicsMode)_mode.SelectedIndex))return;
            // Discard pending presentation evidence, not the last complete same-attempt
            // image. A static desktop may not generate another graphics update.
            AbandonPendingPaint();
            Refresh();
        }

        internal async Task Review()
        {
            if(_review==null || _reviewing || _stop.IsEnabled)return;
            _reviewing=true;
            long generation=++_reviewDisplayGeneration;
            _scope.Text="正在核对本地账号和监听器，不读取密码或建立连接。";
            Refresh();
            try
            {
                var outcome=_review is IDevEnduranceReviewDetails details
                    ? await details.ReviewDetailsWithoutConnectingAsync()
                    : await _review.ReviewWithoutConnectingAsync() ? DevReviewOutcome.Passed : DevReviewOutcome.Undifferentiated;
                if(generation==_reviewDisplayGeneration)_scope.Text=DescribeReview(outcome);
            }
            finally{_reviewing=false;Refresh();}
        }

        private static string DescribeReview(DevReviewOutcome outcome)
        {
            if(outcome==DevReviewOutcome.Passed)
                return "预检已通过，尚未连接。Windows RDP 监听器为共享环境，不是隔离测试。只连接此账号一次；不弹凭据窗口，不会重试或注销其他会话。";
            string reason=outcome switch
            {
                DevReviewOutcome.ProfileUnavailable=>"未找到符合要求的本机测试配置。",
                DevReviewOutcome.ProfileChanged=>"所选测试配置已变更，请重新核对。",
                DevReviewOutcome.GeometryUnavailable=>"配置中的画面尺寸缺失或不受支持。",
                DevReviewOutcome.ModuleUnverified=>"未能核实客户端模块及其接口。",
                DevReviewOutcome.ListenerIdentityUnverified=>"未能核实 Windows RDP 监听器身份。",
                DevReviewOutcome.Superseded=>"此次核对已失效，请重新核对。",
                DevReviewOutcome.Undifferentiated=>"未获得可信绑定，原因未细分。",
                _=>"本机预检发生未分类错误。"
            };
            return reason+" 本次仅做本机预检，未建立网络连接，未尝试登录，也未请求画面。";
        }

        internal void SetVisible(bool visible)
        {
            _controller.SetVisible(visible);
            if(!visible){_controller.AbandonPaint(_pendingPaint);_pendingPaint=null;}
        }

        internal void Refresh(bool mayPaint=false,bool refreshStatus=true)
        {
            var s=_controller.Read();
            if(refreshStatus)
            {
            _start.IsEnabled=!_reviewing && _controller.CanStart;
            _stop.IsEnabled=s.Phase is EndurancePhase.Starting or EndurancePhase.Running or EndurancePhase.Stopping;
            _reviewButton.IsEnabled=!_reviewing && !_stop.IsEnabled;
            string phase=s.Phase switch
            {
                EndurancePhase.Idle=>_start.IsEnabled?"等待手动开始":"未接入已验证的持续原生连接",
                EndurancePhase.Starting=>"正在检查并建立这条测试连接",
                EndurancePhase.Running=>"此连接正在读取；静止画面不等于断线",
                EndurancePhase.Stopping=>"停止中，等待本连接释放；不会强关其它会话",
                EndurancePhase.Stopped=>"本连接已停止",
                EndurancePhase.Faulted=>"本连接结束或失效；没有自动重试",
                _=>"未具备所选账号持续连接能力"
            };
            if(_compact)
            {
                _status.Text=s.Phase==EndurancePhase.Running && s.FramesPainted==0
                    ?"原连接已启动，等待第一张完整画面。":phase;
                if(_geometry?.ReadGeometryStatus().State==DevGeometryState.NegotiationUnprovenOrDifferent)
                    _status.Text="未确认匹配的远程画面尺寸，未切换客户端。";
            }
            else
            {
            static string Age(TimeSpan? age)=>age is {} value ? $"{value.TotalSeconds:0.0} 秒" : "无";
            _status.Text=$"{phase}\n连接时间 {Age(s.Duration)} · 最近新帧 {Age(s.LastFrameAge)} · 最近绘制 {Age(s.LastPaintAge)}\n最近传输活动 {Age(s.LastTransportPulseAge)} · 收到 {s.FramesReceived} / 绘制 {s.FramesPainted} · 替换未显示帧 {s.PendingFramesDropped} / 过期或异常 {s.InvalidOrStaleFrames}";
            if(s.Metrics is {} proof)
            {
                static string Ms(TimeSpan? elapsed)=>elapsed is {} value?$"{value.TotalMilliseconds:0} ms":"–";
                _status.Text += $"\nWindows 登录 {Ms(proof.RequestToNamedLogin)} / WPF 首次新画面 {Ms(proof.RequestToFirstNewWpfPaint)}";
                if(proof.UniqueDisplayedFramesPerActiveSecond is {} fps)
                    _status.Text += $"\n新内容完整帧实际呈现 {fps:0.0} 帧/秒（不是游戏或动效帧率）";
            }
            string actual=s.Graphics.Actual switch
            {
                DevActualGraphicsMode.Normal=>"正常显示",
                DevActualGraphicsMode.Reduced=>"降采样，完整帧合并",
                DevActualGraphicsMode.RemotePaused=>"对端停图已确认",
                DevActualGraphicsMode.AwaitingRemoteResume=>"保持原连接，正在等对端恢复",
                _ when s.Graphics.Degraded=>"仅本地隐藏；未确认对端能停图或 BetterGI 空闲",
                _=>"仅本地隐藏，继续收图和解码"
            };
            _status.Text += $"\n实际画面模式：{actual}";
            if(_bitmap is {} bitmap)_status.Text += $"\n完整画面 {bitmap.PixelWidth} × {bitmap.PixelHeight}";
            if(_geometry?.UsesExplicitGeometry==true)
            {
                var actualGeometry=_geometry.ReadGeometryStatus();
                var latest=_controller.ReadLatestCompleteRaster();
                string Size(DevRdpRasterSize? value)=>value?.ToString()??"未确认";
                _status.Text += $"\n已请求 {Size(actualGeometry.Requested)} ／ 已协商 {Size(actualGeometry.Negotiated)} ／ 最新原始完整帧 {Size(latest)}";
                string? detail=actualGeometry.State switch
                {
                    DevGeometryState.MissingOrUnsupportedConfiguredSize=>"此账号未保存符合试验范围的独立宽高；没有连接。",
                    DevGeometryState.ModuleUnverified=>"没有经过验证的分辨率模块；没有连接。",
                    DevGeometryState.InvalidRequest=>"请求尺寸不在新接口的范围内；没有降级或重试。",
                    DevGeometryState.NegotiationUnprovenOrDifferent=>"当前服务器没有确认完全匹配的尺寸；未显示画面。",
                    _=>null
                };
                if(detail!=null)_status.Text+="\n"+detail;
                if(s.ExactStop==0x106)_status.Text+="\n新帧分辨率与已经确认的尺寸不同；已阻止显示并结束此连接。";
                if(_slot==EnduranceSlot.A2 && (actualGeometry.Negotiated!=null || latest!=null ||
                    actualGeometry.Requested is {MatchesBgi1080:false}))
                    _status.Text+=latest?.MatchesBgi1080==true && actualGeometry.Negotiated==latest &&
                        actualGeometry.Requested==latest && s.Phase==EndurancePhase.Running
                        ?"\nA2 原始分辨率已满足 1920 × 1080；未验证 BGI 运行。"
                        :"\n未验证 A2 满足 BGI 所需 1920 × 1080，不以缩放代替。";
            }
            var selected=s.Graphics.Actual switch
            {
                DevActualGraphicsMode.Normal=>DevCopyMode.Normal,
                DevActualGraphicsMode.Reduced=>DevCopyMode.Reduced,
                DevActualGraphicsMode.RemotePaused=>DevCopyMode.VerifiedRemotePaused,
                _ when s.RequestedMode==DevGraphicsMode.RemotePause=>DevCopyMode.RemotePending,
                _=>DevCopyMode.Hidden
            };
            var copies=_controller.CopiesFor(selected);
            _status.Text += $"\n本模式累计：已验证原生写入 {copies.NativeBytes} B，WPF 写入 {copies.WpfWrites} 次（{copies.WpfBytes} B）";
            _status.Text += $"\n原生输出缓冲申请 {copies.DestinationPolls}/{copies.NativePolls} 次，固定分配 {copies.Allocations} 个（{copies.AllocationBytes} B），背压 {copies.Backpressure} 次，队列丢弃 {copies.QueueDrops} 帧";
            if(s.Output is {} output)
            {
                string? wire=output.State switch
                {
                    DevNativeOutputState.SuppressWritten=>"停图请求已写入原连接；服务器是否停图尚未确认",
                    DevNativeOutputState.ResumeWritten=>"已请求原连接恢复，尚未收到新的完整图",
                    DevNativeOutputState.FreshRasterAfterResume=>"原连接收到恢复后的新完整图；是否已显示另行计数",
                    DevNativeOutputState.Unsupported when s.RequestedMode==DevGraphicsMode.RemotePause=>"服务器未协商输出暂停，继续本地隐藏",
                    _=>null
                };
                if(wire!=null)_status.Text += $"\n{wire}";
            }
            if(s.ExactStop!=0)_status.Text += $"\n读取结束码 {s.ExactStop}";
            }
            }
            if(s.Phase!=EndurancePhase.Running){ClearView();return;}
            if(s.Output is {} outputProof && (outputProof.MayBeSuppressing ||
                outputProof.SameShareNewRasterAfterResume && outputProof.Commands>_invalidatedOutputCommand))
            {
                // Track the protocol command too: the UI timer may miss the intermediate
                // suppressed state while a faster native poll advances to verified resume.
                _invalidatedOutputCommand=outputProof.Commands;
                ClearView();
                if(outputProof.MayBeSuppressing)return;
            }
            if(s.Graphics.Actual is DevActualGraphicsMode.RemotePaused or DevActualGraphicsMode.AwaitingRemoteResume)
            {
                ClearView();
                return;
            }
            if(s.Graphics.Actual==DevActualGraphicsMode.Hidden)
            {
                AbandonPendingPaint();
                _image.Source=null; // hide output, retain its single validated WPF surface
                return;
            }
            if(!mayPaint)return;
            if(_image.Source==null && _bitmap!=null)
                _image.Source=_bitmap; // redisplay; never counts as a newly painted wire frame
            // One latest input slot and one scheduled present; no render backlog.
            // With Stretch=Uniform an Image with no Source can have zero layout area.
            // Prove the laid-out host first; the exact image is checked at presentation.
            if(_pendingPaint!=null || !_image.IsVisible || Root.ActualWidth<=0 || Root.ActualHeight<=0 ||
                PresentationSource.FromVisual(_image)==null) return;
            var frame=_controller.TakeLatest();
            if(frame==null) return;
            using(frame)
            {
                if(frame.BorrowPixels() is not {} source) return;
                if(_bitmap==null || _bitmap.PixelWidth!=frame.Width || _bitmap.PixelHeight!=frame.Height)
                {
                    _bitmap=new WriteableBitmap(frame.Width,frame.Height,96,96,PixelFormats.Bgra32,null);
                    _image.Source=_bitmap;
                }
                // Complete immutable buffer lease, no ToArray or second managed staging surface.
                // This synchronous WPF call finishes reading before the lease can be returned.
                var pin=GCHandle.Alloc(source,GCHandleType.Pinned);
                try
                {
                    _bitmap.WritePixels(new Int32Rect(0,0,frame.Width,frame.Height),
                        pin.AddrOfPinnedObject()+frame.SourceOffset,checked(frame.Width*frame.Height*4),
                        checked(frame.Width*4),0,0);
                    frame.CountWpfWrite();
                }
                finally{pin.Free();}
                _pendingPaint=frame; // identity/revision only after disposal; no extra pixel buffer.
            }
        }

        internal void CompleteDisplayRevision()
        {
            var submitted=_pendingPaint;
            if(submitted==null || !_image.IsVisible || _image.Source!=_bitmap ||
                _image.ActualWidth<=0 || _image.ActualHeight<=0 || PresentationSource.FromVisual(_image)==null) return;
            _pendingPaint=null;
            _controller.NotePainted(submitted);
        }

        private void AbandonPendingPaint()
        {
            _controller.AbandonPaint(_pendingPaint);_pendingPaint=null;
        }

        private void ClearView()
        {
            AbandonPendingPaint();_bitmap=null;_image.Source=null;
        }
    }
}
