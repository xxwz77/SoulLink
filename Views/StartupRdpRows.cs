using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SoulLink.Views;

internal enum StartupRdpAvailability
{
    Ready, SoulLinkPending, SoulLinkAuthorized, SoulLinkRecheck, NotLocal, ManualDelivery, FreeRdpUnavailable, UnknownBackend,
    SoulLinkExplicitOptIn
}

internal sealed record StartupRdpItem(string Id,string Caption,StartupRdpAvailability Availability,bool Selected,bool Native);

internal static class StartupRdpStatus
{
    internal static StartupRdpAvailability Classify(bool soulLink,bool supportedLegacy,bool local,
        bool manualAgent,bool freeRdp,bool freeRdpAvailable,bool nativeAuthorized=false) =>
        soulLink ? manualAgent ? StartupRdpAvailability.ManualDelivery
            : nativeAuthorized ? StartupRdpAvailability.SoulLinkAuthorized : StartupRdpAvailability.SoulLinkPending
        : !supportedLegacy ? StartupRdpAvailability.UnknownBackend
        : !local ? StartupRdpAvailability.NotLocal
        : manualAgent ? StartupRdpAvailability.ManualDelivery
        : freeRdp && !freeRdpAvailable ? StartupRdpAvailability.FreeRdpUnavailable
        : StartupRdpAvailability.Ready;

    internal static string Explain(StartupRdpAvailability value)=>value switch
    {
        StartupRdpAvailability.SoulLinkAuthorized=>"启动时会用 SoulLink RDP 自动连接。",
        StartupRdpAvailability.Ready=>"符合启动时自动连接条件。投送通道仍需会话连接成功。",
        StartupRdpAvailability.SoulLinkPending=>"自动连接尚未就绪，请检查账号设置后重试。",
        StartupRdpAvailability.SoulLinkExplicitOptIn=>"自动连接尚未启用，仍可手动打开画面。",
        StartupRdpAvailability.SoulLinkRecheck=>"连接信息已变化。请先手动打开画面，再回来启用自动连接。",
        StartupRdpAvailability.NotLocal=>"此账号不是本机自动连接账户；启动时跳过。",
        StartupRdpAvailability.ManualDelivery=>"当前启用了手动代理模式；启动时不自动连接此账号。",
        StartupRdpAvailability.FreeRdpUnavailable=>"当前 FreeRDP 后端不可用；启动时不能自动连接此账号。",
        _=>"无法识别此账号的 RDP 客户端；启动时跳过。"
    };

    internal static string Summary(int requested,int ready)=>
        requested==0?"未勾选账号，不会启动自动连接。"
        :requested==ready?$"已勾选 {requested} 个账号，均符合自动连接条件。连接成功后才会投送通道。"
        :ready==0?$"已保留 {requested} 个账号的勾选，但当前没有账号可自动连接。"
        :$"已勾选 {requested} 个：{ready} 个符合自动连接条件，{requested-ready} 个已保留勾选但本次启动会跳过。";
}

// Same WPF rows used by Settings and the offline fixture. No settings or I/O here.
internal sealed class StartupRdpRows
{
    private readonly StackPanel _list;
    private readonly TextBlock _summary;
    private readonly Action<string,bool> _onSelection;
    private readonly Action<string> _onNavigate;
    private readonly List<Row> _rows=new();
    private sealed record Row(StartupRdpItem Item, CheckBox Box, TextBlock Detail,Button Action);

    internal StartupRdpRows(StackPanel list,TextBlock summary,Action<string,bool> onSelection,Action<string> onNavigate)
        =>(_list,_summary,_onSelection,_onNavigate)=(list,summary,onSelection,onNavigate);

    internal void Bind(IReadOnlyList<StartupRdpItem> items)
    {
        _list.Children.Clear();_rows.Clear();
        if(items.Count==0)
        {
            var empty=new TextBlock{Text="尚未配置任何 RDP 账号"};
            empty.SetResourceReference(FrameworkElement.StyleProperty,"Caption");
            _list.Children.Add(empty);
        }
        foreach(var item in items)
        {
            var row=new StackPanel{Margin=new Thickness(0,2,0,8)};
            var box=new CheckBox{Content=item.Caption,IsChecked=item.Selected};
            box.SetResourceReference(FrameworkElement.StyleProperty,"GlassCheckBox");
            var detail=new TextBlock{TextWrapping=TextWrapping.Wrap,Margin=new Thickness(24,2,0,0)};
            detail.SetResourceReference(FrameworkElement.StyleProperty,"Caption");
            var action=new Button{Content="前往此账号",HorizontalAlignment=HorizontalAlignment.Left,Margin=new Thickness(24,4,0,0)};
            action.SetResourceReference(FrameworkElement.StyleProperty,"GhostButton");
            AutomationProperties.SetName(action,item.Caption+"，前往账号页");
            action.Click+=(_,_) =>
            {
                if (item.Availability is StartupRdpAvailability.SoulLinkPending or StartupRdpAvailability.SoulLinkExplicitOptIn)
                {
                    if (box.IsChecked == true)
                    {
                        detail.Text = "正在启用自动连接…";
                        action.Visibility = Visibility.Collapsed;
                        _onSelection(item.Id, true);
                    }
                }
                else _onNavigate(item.Id);
            };
            var binding=new Row(item,box,detail,action);
            // Programmatic bind/Saved preference cannot create native authority.
            if (item.Native)
                box.Click+=(_,_)=>Changed(binding,box.IsChecked==true);
            else
            {
                box.Checked+=(_,_)=>Changed(binding,true);
                box.Unchecked+=(_,_)=>Changed(binding,false);
            }
            row.Children.Add(box);row.Children.Add(detail);row.Children.Add(action);_list.Children.Add(row);
            _rows.Add(binding);
            RefreshRow(binding);
        }
        AutomationProperties.SetLiveSetting(_summary,AutomationLiveSetting.Polite);
        RefreshSummary();
    }

    private void Changed(Row row,bool selected)
    {
        _onSelection(row.Item.Id,selected);
        RefreshRow(row);RefreshSummary();
        if (selected && row.Item.Native && row.Item.Availability is
            (StartupRdpAvailability.SoulLinkPending or StartupRdpAvailability.SoulLinkExplicitOptIn))
        {
            row.Box.ToolTip = row.Detail.Text = "正在启用自动连接…";
            row.Action.Visibility = Visibility.Collapsed;
        }
    }

    private static void RefreshRow(Row row)
    {
        bool selected=row.Box.IsChecked==true;
        row.Detail.Text=!selected && row.Item.Native
            ? "启动时不连接。需要时可手动打开画面。"
            : (selected?"已勾选。":"未勾选。")+StartupRdpStatus.Explain(row.Item.Availability);
        row.Box.ToolTip=row.Detail.Text;
        bool canAuthorize = row.Item.Availability is StartupRdpAvailability.SoulLinkPending or StartupRdpAvailability.SoulLinkExplicitOptIn;
        string action = canAuthorize ? "启用自动连接" : "前往此账号";
        row.Action.Content = action;
        AutomationProperties.SetName(row.Action, row.Item.Caption + "，" + action);
        row.Action.Visibility = selected && (canAuthorize || row.Item.Availability == StartupRdpAvailability.SoulLinkRecheck)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshSummary()
    {
        int requested=_rows.Count(row=>row.Box.IsChecked==true);
        int ready=_rows.Count(row=>row.Box.IsChecked==true && row.Item.Availability is (StartupRdpAvailability.Ready or StartupRdpAvailability.SoulLinkAuthorized));
        _summary.Text=StartupRdpStatus.Summary(requested,ready);
    }
}
