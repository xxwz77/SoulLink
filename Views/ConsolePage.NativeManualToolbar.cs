using System.Windows;
using System.Windows.Input;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private bool _nativeManualIndicatorActive;
    private void WireNativeManualToolbar()=>NativeManualToolbar.Attach(
        InputIndicator,SelectedNativeManualView,RefreshInputIndicator);

    private void BindConnectionTakeover(NativeTab tab, NativeTabLiveView live)
    {
        var button = live.ConnectionTakeoverButton;
        bool mouseRequestsRelease = false;
        button.PreviewMouseLeftButtonDown += (_, _) => mouseRequestsRelease = live.ConnectionTakeoverRequestsRelease;
        button.Click += (_, _) =>
        {
            // Focusing the button can already release a capture. Keep a click
            // made on the release label from reacquiring the same capture.
            bool release = (button.IsMouseOver && mouseRequestsRelease) || live.ConnectionTakeoverRequestsRelease;
            mouseRequestsRelease = false;
            if (!OwnsNativeTab(tab) || !ReferenceEquals(tab.Live, live) || !live.ShowsConnectionInfo) return;
            if (!ReferenceEquals(_viewing, tab.Row)) ActivateNativeTab(tab.Row);
            if (!ReferenceEquals(_viewing, tab.Row)) return;
            live.RequestConnectionTakeover(release);
            RefreshInputIndicator();
        };
    }

    private (bool Native,INativeSelectedManualView? View) SelectedNativeManualView() =>
        SelectedNativeManualView(out _);

    private (bool Native,INativeSelectedManualView? View) SelectedNativeManualView(out NativeTabLiveView? live)
    {
        live=null;
        if(!ViewPage.IsVisible || ConfigPage.Visibility==Visibility.Visible || _viewing is not {} row ||
            !_nativeTabs.TryGetValue(row.Account.Id,out var tab) || !ReferenceEquals(tab.Row,row))
            return (false,null);
        live=OwnsNativeTab(tab)?tab.Live:null;
        return (true,live?.ReadPictureStatus().Ready==true?live.ManualView:null);
    }

    private bool RefreshNativeManualIndicator()
    {
        var (native,view)=SelectedNativeManualView(out var live);
        var visibility = live?.ShowsConnectionInfo == true ? Visibility.Collapsed : Visibility.Visible;
        ModeIndicator.Visibility = InputIndicator.Visibility = visibility;
        if(!native)
        {
            if(_nativeManualIndicatorActive)
            {
                InputIndicator.ClearValue(FrameworkElement.CursorProperty);
                InputIndicator.ToolTip="当前键鼠接管状态";
                _nativeManualIndicatorActive=false;
            }
            return false;
        }
        _nativeManualIndicatorActive=true;
        if(live?.IsReadOnlyGfx==true)
        {
            UpdateInputIndicator(false,false);
            InputLabel.Text="只读画面";
            InputIndicator.Cursor=Cursors.Arrow;
            InputIndicator.ToolTip="此 GFX 画面不接管键鼠";
            if(_viewing is {} retainedRow)RefreshNativePictureHeader(retainedRow,NativeManualCondition.Unavailable);
            return true;
        }
        var state=view?.InspectManualInput()??NativeManualCondition.Unavailable;
        bool protectedInput=state is NativeManualCondition.Locked or NativeManualCondition.Unlocking;
        UpdateInputIndicator(state==NativeManualCondition.Taken,protectedInput);
        InputLabel.Text=state switch
        {
            NativeManualCondition.Taken=>"键鼠已接管",
            NativeManualCondition.Locked=>"键鼠未接管",
            NativeManualCondition.Unlocking=>"正在接管",
            _=>"键鼠未就绪"
        };
        InputIndicator.Cursor=state==NativeManualCondition.Unavailable?Cursors.Arrow:Cursors.Hand;
        InputIndicator.ToolTip=state==NativeManualCondition.Taken
            ?"点击释放此账号的键鼠；离开画面自动释放"
            :"仅对当前已验证且有画面的账号接管键鼠";
        if(_viewing is {} row)RefreshNativePictureHeader(row,state);
        return true;
    }
}
