using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using SoulLink.Models;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private bool _isMainQaView;

    private void ConfigureMainQaView()
    {
        _isMainQaView=true;
        // The offline probe retains the whole normal account XAML and event wiring.
        // Its constructor nevertheless returns before hooks/watchers are attached.
        if(App.IsMainUiQaFixture)return;
        // Reuse exactly the real account page's Open button, its event handler and
        // selected-backend view. Keep config editor, bulk, context, hotkeys, viewer,
        // upload and launch surfaces detached, rather than relying on disabled writes.
        ((Panel)BtnOpenView.Parent).Children.Remove(BtnOpenView);
        ((Panel)ManualDevRdpMount.Parent).Children.Remove(ManualDevRdpMount);
        ((Panel)RdpBackendCombo.Parent).Children.Remove(RdpBackendCombo);
        WindowsRdpBackendOption.IsEnabled=false;
        FreeRdpBackendOption.IsEnabled=false;
        SoulLinkRdpBackendOption.Visibility=Visibility.Visible;
        BtnOpenView.HorizontalAlignment=HorizontalAlignment.Left;
        var controls=new StackPanel();
        controls.Children.Add(new TextBlock{Text="RDP 客户端"});
        controls.Children.Add(RdpBackendCombo);
        controls.Children.Add(BtnOpenView);
        controls.Children.Add(ManualDevRdpMount);
        var close=new Button{Content="关闭当前画面"};
        close.Click+=BtnDisconnect_Click;
        controls.Children.Add(close);
        ((Panel)ViewPage.Parent).Children.Remove(ViewPage);
        var shell=new DockPanel();
        DockPanel.SetDock(controls,Dock.Top);shell.Children.Add(controls);shell.Children.Add(ViewPage);
        Content=shell;
        _isMainQaView=true;
    }

    internal void SelectQaAccount(Account account)
    {
        if(!_isMainQaView || !App.IsMainUiQa || !App.Config.Accounts.Contains(account))
            throw new InvalidOperationException("Account outside QA scope.");
        _manualDevRdp.Suspend();
        _editing=_rows.FirstOrDefault(r=>ReferenceEquals(r.Account,account));
        if(_editing==null){_editing=new UserRow{Account=account};_rows.Add(_editing);}
        if(App.IsMainUiQaFixture)
        {
            ShowConfigPage();
            GeneralSettingsPanel.Visibility=Visibility.Collapsed;
            NoSelectionHint.Visibility=Visibility.Collapsed;
            ConfigPanel.Visibility=Visibility.Visible;
            LoadFreeRdpSettings(account);
            return;
        }
        _manualDevRdp.Bind(ManualDevTarget(account));
        SoulLinkRdpBackendOption.IsEnabled=Services.ManualDevRdpPanel.Eligible(ManualDevTarget(account));
        var loading=_loadingConfig;
        _loadingConfig=true;
        RdpBackendCombo.SelectedItem=account.RdpBackend==RdpClientBackend.SoulLink?SoulLinkRdpBackendOption:null;
        _loadingConfig=loading;
    }

    internal System.Threading.Tasks.Task CloseQaViewAsync()=>CloseNativeTabsForQaExitAsync();

    internal void ShowQaConfigForFixture()=>ShowConfigPage();

    internal void FocusQaNativeTabForFixture(string profile)
    {
        if(!App.IsMainUiQaFixture)throw new InvalidOperationException();
        var row=_rows.Single(r=>r.Account.UserName==profile);
        row.Chip!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent,row.Chip));
    }

    internal void CloseQaNativeTabForFixture()
    {
        if(!App.IsMainUiQaFixture)throw new InvalidOperationException();
        BtnDisconnect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent,BtnDisconnect));
    }

    internal bool IsQaNativeTabForFixture(string profile)
    {
        if(!App.IsMainUiQaFixture)throw new InvalidOperationException();
        bool current = _viewing?.Account.UserName==profile && ViewPage.IsVisible && NativeRdpTabHost.IsVisible &&
            !ConfigPage.IsVisible && _viewing.Console == null &&
            _nativeTabs.TryGetValue(_viewing.Account.Id, out var tab) && OwnsNativeTab(tab) && tab.Surface.IsVisible;
        if (!current)
            Console.Error.WriteLine($"QA native tab expected={profile} current={_viewing?.Account.UserName} page={ViewPage.Visibility}/{ViewPage.IsVisible} nativeHost={NativeRdpTabHost.Visibility}/{NativeRdpTabHost.IsVisible} config={ConfigPage.IsVisible} nativeCount={_nativeTabs.Count}");
        return current;
    }

    internal void VerifyNormalQaSelectorForFixture(bool afterFirstNative)
    {
        if(!_isMainQaView || !App.IsMainUiQaFixture || _editing==null)throw new InvalidOperationException();
        if(RdpBackendCombo.Items.Count!=3 || !RdpBackendCombo.IsVisible ||
           !ReferenceEquals(SoulLinkRdpBackendOption,RdpBackendCombo.Items[2]) ||
           !ReferenceEquals(ManualDevRdpMount.Parent,RdpClientDetailsPanel) ||
           !ReferenceEquals(RdpBackendCombo.Parent,RdpClientConfigPanel) ||
           ((Panel)ManualDevRdpMount.Content).Children.OfType<CheckBox>().Any())
            throw new InvalidOperationException("Not the original three-option account dropdown.");
        var target=ManualDevTarget(_editing.Account);
        if(!afterFirstNative)
        {
            if(!ReferenceEquals(RdpBackendCombo.SelectedItem,WindowsRdpBackendOption) ||
                _manualDevRdp.OwnsExplicitOpen(target))
                throw new InvalidOperationException("Backend was not independent or default was changed.");
            return;
        }
        if(!ReferenceEquals(RdpBackendCombo.SelectedItem,SoulLinkRdpBackendOption) ||
            !_manualDevRdp.OwnsExplicitOpen(target) ||
            _editing.Account.RdpBackend!=RdpClientBackend.SoulLink)
            throw new InvalidOperationException("Selection must set the one per-account backend value.");
        FreeRdpBackendOption.IsEnabled=true; // test only: no FreeRDP component or legacy dial
        RdpBackendCombo.SelectedItem=FreeRdpBackendOption;
        if(_manualDevRdp.OwnsExplicitOpen(target) || _editing.Account.RdpBackend!=RdpClientBackend.FreeRdp)
            throw new InvalidOperationException("FreeRDP did not deselect SoulLink.");
        RdpBackendCombo.SelectedItem=WindowsRdpBackendOption;
        if(_manualDevRdp.OwnsExplicitOpen(target) || _editing.Account.RdpBackend!=RdpClientBackend.Windows)
            throw new InvalidOperationException("Windows RDP did not deselect SoulLink.");
        BtnOpenView.RaiseEvent(new RoutedEventArgs(Button.ClickEvent,BtnOpenView));
    }

    internal async System.Threading.Tasks.Task VerifyNativeBackgroundRefusesForFixtureAsync()
    {
        if(!App.IsMainUiQaFixture || _editing?.Account is not { RdpBackend:RdpClientBackend.SoulLink } account)
            throw new InvalidOperationException();
        var auto=await ConnectOnUiAsync(_editing);
        var retry=await RunSessionOpAsync(account.UserName,Services.FlowRunner.SessionOpKind.Reconnect,0,account.Id);
        var login=await RunSessionOpAsync(account.UserName,Services.FlowRunner.SessionOpKind.Login,0,account.Id);
        if(auto.ok || auto.reason!=Services.RdpBackendPolicy.ManualRequired ||
           retry.ok || retry.msg!=Services.RdpBackendPolicy.ManualRequired ||
           login.ok || login.msg!=Services.RdpBackendPolicy.ManualRequired || _editing.Console!=null)
            throw new InvalidOperationException("Native selection did not fail closed on all non-interactive entry points.");
    }

    internal void ClickQaOpenForFixture()
    {
        if(!_isMainQaView || !App.IsMainUiQaFixture)throw new InvalidOperationException();
        RdpBackendCombo.SelectedItem=SoulLinkRdpBackendOption;
        BtnOpenView.RaiseEvent(new RoutedEventArgs(Button.ClickEvent,BtnOpenView));
    }

    internal void CheckQaOpenFromListForFixture(string accountId)
    {
        if (!App.IsMainUiQaFixture) throw new InvalidOperationException();
        var check = _rows.Single(row => row.Account.Id == accountId).OpenCheckBox!;
        ((IToggleProvider)new CheckBoxAutomationPeer(check)).Toggle();
    }

    internal void ClickQaOpenSelectedForFixture(int count)
    {
        if (!App.IsMainUiQaFixture || !BtnOpenSelected.IsVisible ||
            OpenSelectedText.Text != $"打开所选 {count} 个画面")
            throw new InvalidOperationException("The selected count was not displayed.");
        BtnOpenSelected.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, BtnOpenSelected));
    }

    internal void VerifyQaOpenSelectionScrollForFixture()
    {
        if (!App.IsMainUiQaFixture) throw new InvalidOperationException();
        var extra = Enumerable.Range(1, 40).Select(i => new Account
        {
            Id = $"bulk-open-fixture-{i}", UserName = $"offline-user-{i}", DisplayName = $"离线连接 {i}"
        }).ToArray();
        App.Config.Accounts.AddRange(extra);
        try
        {
            RebuildUserList();
            UpdateLayout();
            var scroll = ConnectionList.FindChildren<ScrollViewer>().First();
            scroll.ScrollToBottom();
            UpdateLayout();
            double offset = scroll.VerticalOffset;
            if (offset <= 0) throw new InvalidOperationException("The account list did not scroll.");
            NameBox.Text = "尚未保存的显示名称";
            CheckQaOpenFromListForFixture(extra[^1].Id);
            UpdateLayout();
            if (!IsRdpOpenSelected(extra[^1].Id) || NameBox.Text != "尚未保存的显示名称" ||
                scroll.VerticalOffset <= 0 || !BtnOpenSelected.IsVisible ||
                BtnOpenSelected.TransformToAncestor(ConnectionList).Transform(default(Point)).Y <
                scroll.TransformToAncestor(ConnectionList).Transform(new Point(0, scroll.ActualHeight)).Y)
                throw new InvalidOperationException("Checking a scrolled row reset the list or editor, or hid the batch button.");
            CheckQaOpenFromListForFixture(extra[^1].Id);
            if (IsRdpOpenSelected(extra[^1].Id) || BtnOpenSelected.IsVisible)
                throw new InvalidOperationException("Clearing the only check did not hide the batch button.");
        }
        finally
        {
            foreach (var account in extra) App.Config.Accounts.Remove(account);
            RebuildUserList();
        }
    }
}
