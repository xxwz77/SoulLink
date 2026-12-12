using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace SoulLink.Services;

// In-process and installed by a reviewed first-party composition only. A provider must
// independently enforce exact account/target authorization and peer trust. No secret
// continuation, fallback, default server, public plugin hook or background start here.
internal interface IManualDevRdpProvider
{
    bool IsAvailableFor(SoulLinkNativeTarget target);
    Task<IAsyncDisposable?> OpenVerifiedAsync(SoulLinkNativeTarget target, ContentControl presentation,
        Func<bool> isCurrent, CancellationToken ct);
}

// Used by the main ConsolePage account editor. Per-account choices are intentionally
// session-local: neither of the saved production backends nor auto-connect is changed.
internal sealed class ManualDevRdpPanel : DockPanel
{
    private readonly IManualDevRdpProvider? _provider;
    private readonly Func<SoulLinkNativeTarget,bool>? _canOfferAcceptance;
    private readonly HashSet<SoulLinkNativeTarget> _selected = new();
    private readonly TextBlock _status = new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,5,0,0)};
    private readonly Button _close = new(){Content="关闭预览",HorizontalAlignment=HorizontalAlignment.Left,Visibility=Visibility.Collapsed};
    private readonly ContentControl _view = new(){Visibility=Visibility.Collapsed,MaxHeight=480,Margin=new Thickness(0,5,0,0)};
    private SoulLinkNativeTarget? _target;
    private CancellationTokenSource? _attempt;
    private IAsyncDisposable? _opened;
    private readonly bool _tabPresentation;

    internal ManualDevRdpPanel(IManualDevRdpProvider? provider,Func<SoulLinkNativeTarget,bool>? canOfferAcceptance=null,bool tabPresentation=false)
    {
        _provider=provider;_canOfferAcceptance=canOfferAcceptance;_tabPresentation=tabPresentation;
        if(tabPresentation)
        {
            _view.MaxHeight=double.PositiveInfinity;
            _view.Margin=new Thickness(0);
            _view.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            _view.VerticalContentAlignment=VerticalAlignment.Stretch;
            _status.Margin=new Thickness(12,8,12,8);
        }
        else Margin=new Thickness(0,10,0,8);
        SetValue(VisibilityProperty,Visibility.Collapsed);
        _status.SetResourceReference(StyleProperty,"Caption");
        _close.SetResourceReference(StyleProperty,"GhostButton");
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_status,System.Windows.Automation.AutomationLiveSetting.Polite);
        SetDock(_status,Dock.Top);SetDock(_close,Dock.Top);
        Children.Add(_status);Children.Add(_close);Children.Add(_view);
        _close.Click+=(_,_)=>{Retire();RefreshChoice();};
    }

    internal static bool Eligible(SoulLinkNativeTarget? target)=>target!=null &&
        !string.IsNullOrWhiteSpace(target.AccountId) && !string.IsNullOrWhiteSpace(target.Login) &&
        target.Port is >0 and <=65535 && Uri.CheckHostName(target.Host)!=UriHostNameType.Unknown;

    internal bool OwnsExplicitOpen(SoulLinkNativeTarget? target)=>
        Eligible(target) && _selected.Contains(target!);

    internal void Bind(SoulLinkNativeTarget? target,bool showUnavailable=false)
    {
        var valid=Eligible(target)?target:null;
        if(_target!=valid)
        {
            Retire();
            _target=valid;
        }
        Visibility=_target==null && !showUnavailable?Visibility.Collapsed:Visibility.Visible;
        if(_attempt==null)RefreshChoice();
    }

    // This is selected only by the account-level RDP client combo box.
    internal void SelectManual(bool manual)
    {
        if(_target==null)return;
        if(manual)_selected.Add(_target);
        else if(_selected.Remove(_target))Retire();
        if(_attempt==null)RefreshChoice();
    }

    internal async Task RetireAsync()
    {
        var previous=_attempt;
        _attempt=null;
        previous?.Cancel();
        var view=_opened;_opened=null;
        ResetView();
        if(view!=null)
        {
            await DisposeViewAsync(view);
            previous?.Dispose();
        }
    }

    internal void Suspend()
    {
        Retire();
        RefreshChoice();
    }

    private bool Available(SoulLinkNativeTarget target)
    {
        try{return _provider?.IsAvailableFor(target)==true;}
        catch(Exception){return false;}
    }

    internal void ShowUnavailable(string message)
    {
        _status.Text=message;
        _status.Visibility=Visibility.Visible;
    }

    internal void ShowAcceptance<T>(SoulLinkNativeTarget target,Func<Func<bool>,T> make,Func<bool> stillSelected)
        where T:FrameworkElement,IAsyncDisposable
    {
        if(_target!=target || !OwnsExplicitOpen(target) || _attempt!=null || _opened!=null)return;
        var lease=new CancellationTokenSource();
        var token=lease.Token;
        _attempt=lease;
        bool OnUi()=>ReferenceEquals(_attempt,lease) && _target==target && OwnsExplicitOpen(target) &&
            !token.IsCancellationRequested && stillSelected();
        bool Current()
        {
            try{return Dispatcher.CheckAccess()?OnUi():
                Dispatcher.Invoke(OnUi,DispatcherPriority.Send,token,TimeSpan.FromSeconds(2));}
            catch(Exception){return false;}
        }
        try
        {
            if(!Current()){Retire();lease.Dispose();return;}
            var acceptance=make(Current);
            _opened=acceptance;
            _view.Content=acceptance;
            _view.Visibility=Visibility.Visible;
            _close.Visibility=_tabPresentation?Visibility.Collapsed:Visibility.Visible;
            // The native tab supplies its own connection state.
            _status.Text="";
            _status.Visibility=Visibility.Collapsed;
        }
        catch(Exception)
        {
            Retire();
            lease.Dispose();
            ShowUnavailable("未能打开此账号的 SoulLink RDP 验证。");
        }
    }

    private void RefreshChoice()
    {
        _status.Visibility=Visibility.Visible;
        _status.Text=_target==null?"SoulLink RDP 需要此账号明确有效的地址、端口和登录名。"
            :!OwnsExplicitOpen(_target)
                ?"RDP 客户端选择按账号保存。"
                :Available(_target) || _canOfferAcceptance?.Invoke(_target)==true?"填写连接信息后，点击「打开画面」。"
                    :"此账号当前没有可用的 SoulLink RDP 后端。";
    }

    // The caller only reaches this method from an explicit account Connect action.
    internal async Task<string?> OpenExplicitAsync(SoulLinkNativeTarget target,Func<bool> stillSelected,Func<bool> legacyOccupied)
    {
        string Fail(string message) { ShowUnavailable(message); return message; }
        const string changed = "此账号的连接配置或授权已更改。";
        if(_target!=target || !OwnsExplicitOpen(target))return Fail(changed);
        if(_attempt!=null || _opened!=null)return null;
        if(legacyOccupied())return Fail("此账号的原画面正在使用。");
        if(!Available(target))return Fail("此账号尚无经验证的 SoulLink RDP 后端。");
        var owned=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token=owned.Token;
        _attempt=owned;
        var host=new ContentControl();
        _view.Content=host;_view.Visibility=Visibility.Visible;
        _close.Visibility=_tabPresentation?Visibility.Collapsed:Visibility.Visible;
        _status.Text="正在使用此账号连接 SoulLink RDP…";
        bool CurrentUi()=>ReferenceEquals(_attempt,owned) && _target==target && OwnsExplicitOpen(target) &&
            !token.IsCancellationRequested && stillSelected() && !legacyOccupied();
        bool Current()
        {
            try{return Dispatcher.CheckAccess()?CurrentUi():
                Dispatcher.Invoke(CurrentUi,DispatcherPriority.Send,token,TimeSpan.FromSeconds(2));}
            catch(Exception){return false;}
        }

        IAsyncDisposable? session=null;
        try
        {
            if(!Current())return ReferenceEquals(_attempt,owned) ? Fail(changed) : changed;
            session=await _provider!.OpenVerifiedAsync(target,host,Current,token);
            if(!Current())
            {
                string message = token.IsCancellationRequested ? "SoulLink RDP 已取消或超时。" : changed;
                return ReferenceEquals(_attempt,owned) ? Fail(message) : message;
            }
            if(session==null || host.Content==null)
                return Fail("SoulLink RDP 未返回经验证的画面。");
            _opened=session;session=null;
            owned.CancelAfter(Timeout.InfiniteTimeSpan);
            if(_tabPresentation)
            {
                _status.Text="";
                _status.Visibility=Visibility.Collapsed;
            }
            else _status.Text="SoulLink RDP 预览已打开。";
            return null;
        }
        catch(Exception)
        {
            return ReferenceEquals(_attempt,owned)
                ? Fail(token.IsCancellationRequested?"SoulLink RDP 已取消或超时。":"SoulLink RDP 连接未完成。")
                : changed;
        }
        finally
        {
            if(session!=null)await DisposeViewAsync(session);
            if(ReferenceEquals(_attempt,owned) && _opened==null)
            {
                _attempt=null;
                ResetView();
            }
            if(!ReferenceEquals(_attempt,owned))owned.Dispose();
        }
    }

    private void Retire()
    {
        var previous=_attempt;_attempt=null;previous?.Cancel();
        var view=_opened;_opened=null;
        if(view!=null){_=DisposeViewAsync(view);previous?.Dispose();}
        ResetView();
    }

    private void ResetView()
    {
        _view.Content=null;_view.Visibility=Visibility.Collapsed;_close.Visibility=Visibility.Collapsed;
        _status.Visibility=Visibility.Visible;
    }

    private static async Task DisposeViewAsync(IAsyncDisposable session)
    {try{await session.DisposeAsync();}catch(Exception){}}
}
