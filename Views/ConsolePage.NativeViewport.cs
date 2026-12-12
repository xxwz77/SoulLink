using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private static readonly (int Mode,string Name)[] NativeScaleChoices=
    [
        (NativeRdpFit.Complete,"等比完整（留边）"), (NativeRdpFit.Cover,"等比铺满（裁边）"),
        (NativeRdpFit.Stretch,"拉伸"), (NativeRdpFit.Original,"原大（1:1）")
    ];
    private static readonly (int Mode,string Name)[] WindowsScaleChoices=
    [
        (0,"跟随窗口"), (1,"拉伸"), (2,"原大（1:1）")
    ];
    private ContextMenu? _nativeScaleMenu;

    private int NativeScaleChoice(Account account)
    {
        if(account.RdpNativeScaleMode is NativeRdpFit.Complete or NativeRdpFit.Stretch or NativeRdpFit.Original or NativeRdpFit.Cover)
            return account.RdpNativeScaleMode.Value;
        int legacy=account.RdpScaleMode>=0?account.RdpScaleMode:App.Config.Settings.RdpScaleMode;
        if(legacy==NativeRdpFit.Original)return legacy;
        return ViewportAspectRequested || legacy==NativeRdpFit.Complete?NativeRdpFit.Complete:NativeRdpFit.Stretch;
    }

    private int ReadScaleChoice(Account account)=>account.RdpBackend==RdpClientBackend.SoulLink?NativeScaleChoice(account):
        account.RdpScaleMode>=0?account.RdpScaleMode:0;

    private void SaveScaleChoice(Account account)
    {
        int current=ReadScaleChoice(account);
        int selected=TagOf(ScaleCombo,current);
        if(account.RdpBackend!=RdpClientBackend.SoulLink)
        {
            if(selected is >=0 and <=3)account.RdpScaleMode=selected;
        }
        else if(selected!=current && NativeScaleChoices.Any(choice=>choice.Mode==selected))
            account.RdpNativeScaleMode=selected;
    }

    private void RefreshNativeScaleControls(bool native)
    {
        var row=_viewing;
        bool pageVisible=_initialized && ViewPage.Visibility==Visibility.Visible && row!=null;
        var windows=!native && row!=null?FindTile(row):null;
        bool nativeReady=native && CurrentNativePresentationView()?.ReadPictureStatus().Ready==true;
        bool windowsReady=windows!=null && OwnsWindowsScaleTile(windows);
        bool inline=nativeReady && row!=null && UseTileConnectionCommands(row) ||
            windowsReady && UseWindowsTileConnectionCommands(windows!);
        bool top=pageVisible && (nativeReady || windowsReady) && !inline;
        BtnNativeScale.Visibility=top && !_isFullScreen?Visibility.Visible:Visibility.Collapsed;
        BtnFullScreenNativeScale.Visibility=top?Visibility.Visible:Visibility.Collapsed;
        if(top)
        {
            string label=nativeReady?
                ScaleLabel(NativeScaleChoices,NativeScaleChoice(row!.Account)):
                ScaleLabel(WindowsScaleChoices,WindowsScaleChoice(row!.Account));
            BtnNativeScale.Content=BtnFullScreenNativeScale.Content=CompactScale(label);
            BtnNativeScale.ToolTip=BtnFullScreenNativeScale.ToolTip=nativeReady?"缩放：" + label:
                WindowsScaleHelp(windows!);
        }
        RefreshTileScaleButtons();
    }

    private void NativeScaleMenu_Click(object sender,RoutedEventArgs e)
    {
        if(sender is not Button anchor || _viewing is not {} row)return;
        if(_nativeTabs.TryGetValue(row.Account.Id,out var tab) && ReferenceEquals(tab.Row,row) && tab.Live is {} live)
            OpenNativeScaleMenu(anchor,tab,live);
        else if(FindTile(row) is {} tile)OpenWindowsScaleMenu(anchor,tile);
    }

    private static string ScaleLabel((int Mode,string Name)[] choices,int mode)=>
        choices.First(choice=>choice.Mode==mode).Name;

    private static int WindowsScaleChoice(Account account)=>
        NormalizeWindowsScale(account.RdpScaleMode>=0?account.RdpScaleMode:App.Config.Settings.RdpScaleMode);
    private static int NormalizeWindowsScale(int mode)=>mode switch {0=>0,1 or 3=>1,_=>2};

    private void BindTileScaleButton(Button button,UserRow row)
    {
        if(!_nativeTabs.TryGetValue(row.Account.Id,out var tab) || !ReferenceEquals(tab.Row,row) || tab.Live is not {} live)return;
        button.Click+=(_,_)=>OpenNativeScaleMenu(button,tab,live);
        SetTileScaleButton(button,UseTileConnectionCommands(row) && live.ReadPictureStatus().Ready,
            ScaleLabel(NativeScaleChoices,NativeScaleChoice(tab.Account)));
    }

    private void BindWindowsTileScale(Button button,Tile tile)
    {
        button.Click+=(_,_)=>OpenWindowsScaleMenu(button,tile);
        SetTileScaleButton(button,UseWindowsTileConnectionCommands(tile),
            ScaleLabel(WindowsScaleChoices,WindowsScaleChoice(tile.Row.Account)));
    }

    private void RefreshTileScaleButtons()
    {
        foreach(var tab in _nativeTabs.Values)
        {
            if(tab.Live is not {} live)continue;
            SetTileScaleButton(live.TileScaleButton,UseTileConnectionCommands(tab.Row) && live.ReadPictureStatus().Ready,
                ScaleLabel(NativeScaleChoices,NativeScaleChoice(tab.Account)));
        }
        foreach(var tile in _tiles)
        {
            SetTileScaleButton(tile.ScaleButton,UseWindowsTileConnectionCommands(tile),
                ScaleLabel(WindowsScaleChoices,WindowsScaleChoice(tile.Row.Account)));
            if(tile.ScaleButton.Visibility==Visibility.Visible)tile.ScaleButton.ToolTip=WindowsScaleHelp(tile);
        }
    }

    private static void SetTileScaleButton(Button button,bool show,string label)
    {
        button.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        if (!show) return;
        button.Content = CompactScale(label);
        button.ToolTip = "缩放：" + label;
    }

    private static string CompactScale(string label) => label switch
        {
            "等比完整（留边）" => "等比完整",
            "等比铺满（裁边）" => "等比铺满",
            "原大（1:1）" => "原大 1:1",
            _ => label
        };

    private void OpenNativeScaleMenu(Button anchor,NativeTab tab,NativeTabLiveView live)
    {
        var opened=live.ReadPictureStatus();
        bool Current()
        {
            if(!OwnsNativeTab(tab) || !ReferenceEquals(tab.Live,live) ||
                !ScaleAnchorStillOwns(anchor,tab.Row,live.TileScaleButton))return false;
            var status=live.ReadPictureStatus();
            return status.Ready && status.Status.Generation==opened.Status.Generation && status.Status.Attempt==opened.Status.Attempt;
        }
        if(!opened.Ready || !Current())return;
        OpenScaleMenu(anchor,NativeScaleChoices,NativeScaleChoice(tab.Account),mode=>
        {
            if(!Current())return;
            tab.Account.RdpNativeScaleMode=mode;
            ConfigStore.Save(App.Config);
            if(live.ApplyGpuViewportFit(new(mode,false)) is {} raster)tab.Raster=raster;
            RefreshViewportAspect();
        });
    }

    private bool OwnsWindowsScaleTile(Tile tile)=>_tiles.Contains(tile) && _rows.Contains(tile.Row) &&
        tile.Row.Account.RdpBackend==RdpClientBackend.Windows && ReferenceEquals(tile.Row.Console,tile.Console) &&
        !HasNativeTab(tile.Row) && tile.Console.IsConnected && !tile.Console.UsesFreeRdp;

    private bool UseWindowsTileConnectionCommands(Tile tile)=>CurrentLayoutMode!=ConsoleLayoutMode.Single &&
        !tile.Row.Account.RdpHideConnectionInfo && tile.Header.Visibility==Visibility.Visible && OwnsWindowsScaleTile(tile);

    private bool ScaleAnchorStillOwns(Button anchor,UserRow row,Button inline)=>anchor.IsVisible &&
        (ReferenceEquals(anchor,inline) || (ReferenceEquals(anchor,BtnNativeScale) ||
            ReferenceEquals(anchor,BtnFullScreenNativeScale)) && ReferenceEquals(_viewing,row));

    private static string WindowsScaleHelp(Tile tile)
    {
        int active=NormalizeWindowsScale(tile.Console.WindowsConnectionScaleMode);
        int saved=WindowsScaleChoice(tile.Row.Account);
        if(active==saved)return "Windows RDP 缩放设置在下次连接时生效。";
        return $"当前为{ScaleLabel(WindowsScaleChoices,active)}。已保存{ScaleLabel(WindowsScaleChoices,saved)}，重连后生效。";
    }

    private void OpenWindowsScaleMenu(Button anchor,Tile tile)
    {
        if(!OwnsWindowsScaleTile(tile) || !ScaleAnchorStillOwns(anchor,tile.Row,tile.ScaleButton))return;
        var account=tile.Row.Account;
        int generation=tile.Console.ConnectionGeneration;
        OpenScaleMenu(anchor,WindowsScaleChoices,WindowsScaleChoice(account),mode=>
        {
            if(!OwnsWindowsScaleTile(tile) || !ReferenceEquals(account,tile.Row.Account) ||
                !ScaleAnchorStillOwns(anchor,tile.Row,tile.ScaleButton) ||
                tile.Console.ConnectionGeneration!=generation || WindowsScaleChoice(account)==mode)return;
            account.RdpScaleMode=mode;
            ConfigStore.Save(App.Config);
            RefreshViewportAspect();
        },"Windows RDP 下次连接时应用已保存的缩放选择。");
    }

    private void OpenScaleMenu(Button anchor,(int Mode,string Name)[] choices,int current,Action<int> apply,string? tooltip=null)
    {
        var menu=new ContextMenu {PlacementTarget=anchor,Placement=PlacementMode.Bottom};
        foreach(var choice in choices)
        {
            var option=new MenuItem {Header=choice.Name,IsCheckable=true,IsChecked=choice.Mode==current,ToolTip=tooltip};
            option.Click+=(_,_)=>apply(choice.Mode);
            menu.Items.Add(option);
        }
        if(_nativeScaleMenu!=null)_nativeScaleMenu.IsOpen=false;
        _nativeScaleMenu=menu;
        anchor.ContextMenu=menu;
        menu.IsOpen=true;
    }
    private DevRdpRasterSize? ActiveNativeRaster =>
        _viewing!=null && _nativeTabs.TryGetValue(_viewing.Account.Id,out var tab) &&
        ReferenceEquals(tab.Row,_viewing) && OwnsNativeTab(tab) ? tab.Raster : null;

    private void BindNativeViewport(NativeTab tab)
    {
        if(tab.Surface.Tag is NativeRdpViewportBinding)return;
        tab.Surface.Tag=new NativeRdpViewportBinding(
            ()=>new(NativeScaleChoice(tab.Account),false),
            (width,height)=>{
                if(!OwnsNativeTab(tab) || DevRdpRasterSize.Observed(width,height) is not {} raster ||
                    tab.Raster==raster)return;
                tab.Raster=raster;
                if(ReferenceEquals(tab.Row,_viewing))RefreshViewportAspect();
            });
    }

    internal void SetNativeViewportForOfflineFixture(int mode,bool locked)
    {
        if(!App.IsMainUiQaFixture || _viewing==null)throw new InvalidOperationException();
        _initialized=true; // normal production ConsolePage.Activate sets this
        _viewing.Account.RdpNativeScaleMode=mode;
        App.Config.Settings.RdpLockSingleViewportAspect=locked;
        RefreshViewportAspect();
    }

    private void RefreshExistingScaleChoiceFor(Account account)
    {
        const string legacy="跟随窗口（自动调整远端分辨率）";
        bool native=account.RdpBackend==RdpClientBackend.SoulLink;
        string text=native?"等比完整（留边）":legacy;
        if(!Equals(RdpFitScaleOption.Content,text))RdpFitScaleOption.Content=text;
        RdpNativeCoverOption.Visibility=native?Visibility.Visible:Visibility.Collapsed;
        RdpNativeCoverOption.IsEnabled=native;
        string original=native?
            "原大小（远程像素与屏幕像素 1:1）":"原大小（固定分辨率，不缩放）";
        if(!Equals(RdpOriginalScaleOption.Content,original))RdpOriginalScaleOption.Content=original;
    }
}
