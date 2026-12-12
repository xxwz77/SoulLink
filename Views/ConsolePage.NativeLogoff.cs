using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Controls;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    internal const string NativeLogoffUnavailable="尚未核验此画面对应的 Windows 会话，不能注销。断开画面不会注销，应用仍可继续运行。";
    private const string LegacyLogoffHint="注销该用户并关闭他的所有程序（不可恢复）";
    private sealed record CurrentNativeLogoff(NativeTab Tab,NativeTabLiveView View,
        long Generation,int Attempt,NativeTabLogoffCommand.Owner Owner);
    private sealed record OfflineNativeLogoffHooks(Func<NativeTabLogoffCommand.Owner,bool> WindowsCurrent,
        Func<NativeTabLogoffCommand.Owner,bool> Confirm,Func<NativeTabLogoffCommand.Owner,Func<bool>,Task<bool>> Request);
    private OfflineNativeLogoffHooks? _offlineLogoff;

    private void OnNativePictureOrLogoffChanged(UserRow row)
    {
        RefreshNativePictureHeader(row);
        if(ReferenceEquals(row,_viewing))RefreshViewLogoffAffordance();
        RefreshRemoteViewportMask();
    }

    private CurrentNativeLogoff? ReadNativeLogoff(UserRow? row)
    {
        if(row==null || !ReferenceEquals(row,_viewing) || !_nativeTabs.TryGetValue(row.Account.Id,out var tab) ||
            !ReferenceEquals(tab.Row,row) || !OwnsNativeTab(tab) || AccountScope.IsPrimaryUser(row.Account) ||
            !AccountScope.IsAllowed(row.Account) || !AccountScope.UsesLocalDelivery(row.Account) ||
            !App.Config.Accounts.Any(a=>ReferenceEquals(a,row.Account)) || tab.Live is not {} view ||
            tab.Target is not { } configured || ExactNativeTabTarget(configured) is not { } verified)
            return null;
        var (state,ready)=view.ReadPictureStatus();
        if(!ready || view.ReadNativeLogoffOwner() is not {} owner ||
            owner.Peer.Approval.Target!=verified.Target || state.Generation<=0 || state.Attempt<=0 ||
            (row.Account.SessionId > 0 && row.Account.SessionId != owner.Windows.Id))
            return null;
        return new(tab,view,state.Generation,state.Attempt,owner);
    }

    private void RefreshViewLogoffAffordance()
    {
        bool native=HasNativeTab(_viewing);
        var visibility=native || RdpConsole.UsesLocalSession(_viewing?.Account)?Visibility.Visible:Visibility.Collapsed;
        BtnLogoff.Visibility=MoreViewLogoff.Visibility=visibility;
        var available=native?ReadNativeLogoff(_viewing):null;
        bool supported=!native || available is {} proof && proof.View.CanReserveConfirmedLogoff(proof.Generation,proof.Attempt);
        BtnLogoff.IsEnabled=MoreViewLogoff.IsEnabled=supported && !_logoffInProgress;
        string hint=supported?LegacyLogoffHint:available!=null?
            "本次连接的注销操作已锁定，不会重复提交。请先核对 Windows 会话。":NativeLogoffUnavailable;
        BtnLogoff.ToolTip=MoreViewLogoff.ToolTip=hint;
        ToolTipService.SetShowOnDisabled(BtnLogoff,!supported);
        ToolTipService.SetShowOnDisabled(MoreViewLogoff,!supported);
        if(!supported)
        {
            AutomationProperties.SetHelpText(BtnLogoff,hint);
            AutomationProperties.SetHelpText(MoreViewLogoff,hint);
        }
        else
        {
            BtnLogoff.ClearValue(AutomationProperties.HelpTextProperty);
            MoreViewLogoff.ClearValue(AutomationProperties.HelpTextProperty);
        }
    }

    private async Task RequestNativeViewLogoffAsync(UserRow row)
    {
        if(_logoffInProgress || ReadNativeLogoff(row) is not {} agreed ||
            !agreed.View.CanReserveConfirmedLogoff(agreed.Generation,agreed.Attempt))return;
        _logoffInProgress=true;
        RefreshViewLogoffAffordance();
        try
        {
            bool Same(NativeTabLogoffCommand.Owner exact)
            {
                var current=ReadNativeLogoff(row);
                if(current!=agreed || !ReferenceEquals(current.Tab,agreed.Tab) || !ReferenceEquals(current.Owner,exact))
                    return false;
                try
                {
                    return App.IsMainUiQaFixture
                        ? _offlineLogoff?.WindowsCurrent(exact)==true
                        : NativeTabLogoffCommand.SameWindows(exact,WtsSessionQuery.WTSGetActiveConsoleSessionId(),static id=>RdpSessionOperation.Inspect(id,requireActualDisconnectedState:true));
                }
                catch(Exception){return false;}
            }
            bool Ask(NativeTabLogoffCommand.Owner exact)
            {
                if(App.IsMainUiQaFixture)return _offlineLogoff?.Confirm(exact)==true;
                var confirm=new LogoffConfirmWindow(row.Account.Caption,row.Account.UserName,exact.Windows.Id)
                {Owner=Window.GetWindow(this)};
                return confirm.ShowDialog()==true;
            }
            async Task<bool> Request(NativeTabLogoffCommand.Owner exact,Func<bool> authorize)
            {
                if(App.IsMainUiQaFixture)
                    return _offlineLogoff!=null && await _offlineLogoff.Request(exact,authorize);
                var result=await RdpSessionOperation.LogoffLocalAsync(exact.Windows,authorize,requireCompletion:true);
                return result.ok;
            }
            var result=await NativeTabLogoffCommand.ExecuteAsync(agreed.Owner,Same,Ask,
                exact=>ReferenceEquals(exact,agreed.Owner) && agreed.View.ReserveConfirmedLogoff(agreed.Generation,agreed.Attempt),
                Request);
            if(result==NativeLogoffOutcome.Confirmed)
            {
                if(!App.IsMainUiQaFixture)LogBus.Ok("已注销 "+row.Account.Caption,"Windows 已确认该会话退出。");
                if(OwnsNativeTab(agreed.Tab) && ReferenceEquals(agreed.Tab.Live,agreed.View) &&
                    agreed.View.ReadStatus().Generation==agreed.Generation)
                {
                    if(ReferenceEquals(_viewing,row))CloseViewPage(row);
                    else {ReleaseNativeTab(agreed.Tab);RenderTabs();}
                }
            }
            else if(!App.IsMainUiQaFixture && result is NativeLogoffOutcome.Changed or NativeLogoffOutcome.Unconfirmed)
                LogBus.Warn("未确认注销",result==NativeLogoffOutcome.Changed?"会话身份已变更，未注销。":"未确认该 Windows 会话退出。不会自动重试注销。");
        }
        catch(Exception)
        {
            if(!App.IsMainUiQaFixture)LogBus.Warn("未确认注销","未能核验此 Windows 会话，不会重试。");
        }
        finally
        {
            _logoffInProgress=false;
            RefreshViewLogoffAffordance();
        }
    }
}
