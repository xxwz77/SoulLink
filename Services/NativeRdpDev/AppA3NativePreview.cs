using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SoulLink.Services;

internal interface IFirstPartyAppA3Credentials
{
    BoundDevA3.Selection? ReadBoundSelection();
    bool IsStillCurrent(BoundDevA3.Selection same);
    string ConsumeExistingFor(BoundDevA3.Selection same);
}

#if NATIVE_RDP_STANDALONE_PREVIEWS
// Owned by the existing SoulLink App, not an out-of-process credential utility.
// This test window initializes no MainWindow, schedulers, agents or ordinary RDP clients.
internal sealed class AppA3NativePreview : Window
{
    private readonly IFirstPartyAppA3Credentials _dev;
    private readonly string _candidate;
    private readonly ContentControl _image=new();
    private readonly TextBlock _message=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,8)};
    private readonly Button _review=new(){Content="核对 A3 试连条件"};
    private readonly Button _try=new(){Content="确认共享风险并尝试一次 A3",IsEnabled=false,Margin=new Thickness(8,0,0,0)};
    private BoundDevA3.Selection? _selection;
    private DateTimeOffset _reviewExpires;
    private CancellationTokenSource? _lifetime;
    private Task? _run;
    private ITrustedSoulLinkNativeSession? _owned;
    private bool _spent,_safeToClose,_closing;

    internal AppA3NativePreview(IFirstPartyAppA3Credentials dev,string candidate)
    {
        _dev=dev;_candidate=candidate;
        Title="SoulLink RDP · A3 DEV 一次试验";
        Width=850;Height=620;WindowStartupLocation=WindowStartupLocation.CenterScreen;
        var layout=new DockPanel(){Margin=new Thickness(16)};
        var buttons=new StackPanel{Orientation=Orientation.Horizontal};
        buttons.Children.Add(_review);buttons.Children.Add(_try);
        DockPanel.SetDock(buttons,Dock.Top);layout.Children.Add(buttons);
        DockPanel.SetDock(_message,Dock.Top);layout.Children.Add(_message);
        layout.Children.Add(new ScrollViewer{Content=_image,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        Content=layout;
        _message.Text="专用试验窗口，不启动 DEV 计划。没有连接或读取保存的密码。";
        _review.Click+=async (_,_)=>await Review();
        _try.Click+=(_,_)=>ConfirmClick();
        Closing+=OnClosing;
    }

    private async Task Review()
    {
        if(_spent || _closing) return;
        _review.IsEnabled=false;_try.IsEnabled=false;_selection=null;
        try
        {
            var safe=await Task.Run(() =>
            {
                using var native=A3PinnedNativeBundle.Open(_candidate);
                return native?.VerifyNoSessionGuard()==true;
            });
            if(_closing || _spent) return;
            if(!safe){_message.Text="未核实匹配的本机组件。没有连接或读取密码。";return;}
            _selection=_dev.ReadBoundSelection();
            if(_selection==null)
            {
                _message.Text="组件已核对，但此进程没有原 DEV 的现有 A3 保存配置绑定。没有读取密码或连接。";
                return;
            }
            _reviewExpires=DateTimeOffset.UtcNow.AddMinutes(1);
            _message.Text="只试 A3 一次。共享的 Windows RDP 监听器不是隔离环境；Windows 会话策略可能影响已有画面。此工具不主动操作、断开或注销 A1/A4，不弹凭据输入，也不重试。确认接受该风险后再点右侧按钮。";
            _try.IsEnabled=true;
        }
        catch(Exception){_message.Text="无法只读确认试连条件。没有发起连接。";}
        finally {if(!_spent && !_closing)_review.IsEnabled=true;}
    }

    private void ConfirmClick()
    {
        if(_spent || _closing || _selection is not { } approved || DateTimeOffset.UtcNow>=_reviewExpires ||
            !_dev.IsStillCurrent(approved))
        {
            _try.IsEnabled=false;
            _message.Text="这次准备已过期/变化。没有发起连接。";
            return;
        }
        // This click alone is the fresh in-person consent for the REVIEWED shared risk.
        // There is no consent file, old token, startup action, password dialog or fake isolation.
        var authorization=A3OwnerConfirmedSharedOnce.AfterExplicitSharedConsent(approved.Target);
        if(authorization==null){_try.IsEnabled=false;return;}
        _spent=true;_try.IsEnabled=false;_review.IsEnabled=false;
        _lifetime=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        _message.Text="正在尝试一次 A3。仅使用 DEV 已保存凭据，不会请你输入。";
        _run=Open(approved,authorization,_lifetime);
    }

    private async Task Open(BoundDevA3.Selection selected,A3OwnerConfirmedSharedOnce authority,
        CancellationTokenSource lifetime)
    {
        var token=lifetime.Token;
        bool Current()=>!token.IsCancellationRequested && !_closing && _dev.IsStillCurrent(selected);
        var trace=new A3DevTrace();
        trace.Mark(A3DevMarker.OwnerConfirmed);
        var phase=SoulLinkNativeStage.Unavailable;
        try
        {
            var route=new SoulLinkRdpNativeRoute(selected.Target.AccountId,
                new SoulLinkA3ComposedBackend(new PinnedA3CandidateRuntime(authority,_candidate)));
            var result=await route.OpenAsync(selected.Target,_image,Current,()=>_dev.ConsumeExistingFor(selected),token,trace);
            phase=result.Stage;
            if(_closing || token.IsCancellationRequested)
            {
                if(result.Session!=null) await SoulLinkRdpNativeRoute.RetireAsync(result.Session);
                return;
            }
            _owned=result.Session;
            if(_owned!=null) lifetime.CancelAfter(Timeout.Infinite);
            _message.Text=result.Stage switch
            {
                SoulLinkNativeStage.Ready=>"已核实同一条 A3 连接的 Windows 登录和 WPF 首帧。关闭此窗只释放本试验连接。",
                SoulLinkNativeStage.Activated=>"RDP 已激活，但未确认 Windows 具名登录和首帧；不是连接成功。",
                SoulLinkNativeStage.LoggedOn=>"已核实 A3 Windows 登录，尚未确认首帧。",
                SoulLinkNativeStage.CredentialUnavailable=>"原 DEV 没有可用的保存凭据。没有弹窗、没有其他凭据来源。",
                SoulLinkNativeStage.CredentialRejected=>"保存凭据未通过。不会提示重输或重新试连。",
                _=>"本次 A3 未就绪。未改 Windows 设置、未切换后端、不会自动重试。"
            };
        }
        catch(Exception){if(!_closing)_message.Text="本次 A3 未就绪。不会自动重试。";}
        finally
        {
            if(token.IsCancellationRequested || _closing) trace.Mark(A3DevMarker.RevokedOrCancelled);
            string? local=trace.SaveLocal(phase);
            if(!_closing) _message.Text += Environment.NewLine + trace.Summary() +
                (local==null ? "。" : "。本机诊断文件："+local);
        }
    }

    private async void OnClosing(object? sender,CancelEventArgs e)
    {
        if(_safeToClose) return;
        e.Cancel=true;
        if(_closing) return;
        _closing=true;
        try
        {
            _lifetime?.Cancel();
            if(_run!=null) await _run;
            if(_owned!=null) await SoulLinkRdpNativeRoute.RetireAsync(_owned);
        }
        finally
        {
            _lifetime?.Dispose(); _safeToClose=true;
            _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }
}
#endif
