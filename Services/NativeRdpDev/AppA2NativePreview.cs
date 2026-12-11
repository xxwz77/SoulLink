using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SoulLink.Services;

internal interface IA2FirstPartyPreviewModule
{
    // All validation here is local metadata only. Creating the backend may not open a socket.
    A2ListenerBindingProof? CheckExactLocalBinding(SoulLinkNativeTarget configured);
    ITrustedSoulLinkNativeBackend? CreateBackendAfterConsent(SoulLinkNativeTarget configured,A2ListenerBindingProof reviewedProof);
}

internal interface IFirstPartyAppA2Credentials
{
    BoundDevA2.Selection? ReadBoundSelection();
    bool IsStillCurrent(BoundDevA2.Selection same);
    string ConsumeExistingFor(BoundDevA2.Selection same);
}

#if NATIVE_RDP_STANDALONE_PREVIEWS
// Owned by the existing SoulLink App, not an out-of-process credential utility.
// This test window initializes no MainWindow, schedulers, agents or ordinary RDP clients.
internal sealed class AppA2NativePreview : Window
{
    private readonly IFirstPartyAppA2Credentials _dev;
    private readonly IA2FirstPartyPreviewModule _candidate;
    private readonly ContentControl _image=new();
    private readonly TextBlock _message=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,8)};
    private readonly Button _review=new(){Content="核对 A2 试连条件"};
    private readonly Button _try=new(){Content="确认共享风险并尝试一次 A2",IsEnabled=false,Margin=new Thickness(8,0,0,0)};
    private BoundDevA2.Selection? _selection;
    private A2ListenerBindingProof? _reviewedProof;
    private DateTimeOffset _reviewExpires;
    private CancellationTokenSource? _lifetime;
    private Task? _run;
    private ITrustedSoulLinkNativeSession? _owned;
    private bool _spent,_safeToClose,_closing;

    internal AppA2NativePreview(IFirstPartyAppA2Credentials dev,IA2FirstPartyPreviewModule candidate)
    {
        _dev=dev;_candidate=candidate;
        Title="SoulLink RDP · A2 DEV 一次试验";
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
        _review.IsEnabled=false;_try.IsEnabled=false;_selection=null;_reviewedProof=null;
        try
        {
            var selection=_dev.ReadBoundSelection();
            if(selection is null || !BoundDevA2.Exact(selection.Target))
            {
                _message.Text="未发现唯一且明确配置的 A2 本机身份、IPv4 回环地址和端口。未读取凭据或连接。";
                return;
            }
            var proof=await Task.Run(()=>_candidate.CheckExactLocalBinding(selection.Target));
            if(_closing || _spent) return;
            if(proof is null || !_dev.IsStillCurrent(selection))
            {
                _message.Text="A2 的配置、Windows 监听器或证书未取得同一目标证明。未读取凭据或连接。";
                return;
            }
            _selection=selection;_reviewedProof=proof;
            _reviewExpires=DateTimeOffset.UtcNow.AddMinutes(1);
            _message.Text=$"A2 本机预检通过（{selection.Target.Host}:{selection.Target.Port}）。只试一次；共享 Windows RDP 监听器不是隔离。不会主动操作或注销其它会话，不弹凭据输入，也不重试。需要看到登录与首帧的不同结果。";
            _try.IsEnabled=true;
        }
        catch(Exception){_message.Text="无法只读确认试连条件。没有发起连接。";}
        finally {if(!_spent && !_closing)_review.IsEnabled=true;}
    }

    private void ConfirmClick()
    {
        if(_spent || _closing || _selection is not { } approved || _reviewedProof is not {} proof ||
            DateTimeOffset.UtcNow>=_reviewExpires ||
            !_dev.IsStillCurrent(approved))
        {
            _try.IsEnabled=false;
            _message.Text="这次准备已过期/变化。没有发起连接。";
            return;
        }
        // This click alone is the fresh in-person consent for the REVIEWED shared risk.
        // There is no consent file, old token, startup action, password dialog or fake isolation.
        _spent=true;_try.IsEnabled=false;_review.IsEnabled=false;
        _lifetime=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        _message.Text="正在尝试一次 A2。仅使用 DEV 已保存凭据，不会请你输入。";
        _run=Open(approved,proof,_lifetime);
    }

    private async Task Open(BoundDevA2.Selection selected,A2ListenerBindingProof proof,CancellationTokenSource lifetime)
    {
        var token=lifetime.Token;
        bool Current()=>!token.IsCancellationRequested && !_closing && _dev.IsStillCurrent(selected);
        var trace=new A3DevTrace();
        trace.Mark(A3DevMarker.OwnerConfirmed);
        var phase=SoulLinkNativeStage.Unavailable;
        try
        {
            var backend=_candidate.CreateBackendAfterConsent(selected.Target,proof);
            if(backend is null || !Current())
            {
                if(!_closing) _message.Text="已核对的 A2 授权已变化，未连接或读取凭据。";
                return;
            }
            var route=SoulLinkRdpNativeRoute.ForFirstPartyA2Preview(selected.Target.AccountId,backend);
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
                SoulLinkNativeStage.Ready=>"已核实同一条 A2 连接的 Windows 登录和 WPF 首帧。关闭此窗只释放本试验连接。",
                SoulLinkNativeStage.Activated=>"RDP 已激活，但未确认 Windows 具名登录和首帧；不是连接成功。",
                SoulLinkNativeStage.LoggedOn=>"已核实 A2 Windows 登录，但尚未验证首帧。这不是登录失败。试验不要求 Explorer 出现。",
                SoulLinkNativeStage.CredentialUnavailable=>"原 DEV 没有可用的保存凭据。没有弹窗、没有其他凭据来源。",
                SoulLinkNativeStage.CredentialRejected=>"保存凭据未通过。不会提示重输或重新试连。",
                _=>"本次 A2 未就绪。未改 Windows 设置、未切换后端、不会自动重试。"
            };
        }
        catch(Exception){if(!_closing)_message.Text="本次 A2 未就绪。不会自动重试。";}
        finally
        {
            if(token.IsCancellationRequested || _closing) trace.Mark(A3DevMarker.RevokedOrCancelled);
            string? local=trace.SaveLocalA2(phase);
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
