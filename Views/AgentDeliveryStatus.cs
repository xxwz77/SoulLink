using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

internal readonly record struct AgentDeliveryStatus(EngineState State, string Detail, string Versions)
{
    internal DeliveryChannelSummary? Channels { get; init; }
    internal DeliveryChannelSummary? LanChannels { get; init; }

    internal static AgentDeliveryStatus Inspect(AgentDeliveryMode mode)
    {
        if (mode == AgentDeliveryMode.Manual)
            return WithChannels(mode, EngineState.NotRunning, "请在目标 Windows 账户的桌面启动 SoulLink.Agent.exe。", "");
        if (mode == AgentDeliveryMode.SystemTask)
        {
            try
            {
                var scheduled = SystemLauncher.InspectScheduledDeployment(out var component, out var package);
                if (!SystemLauncher.IsElevated && scheduled != EngineState.Error)
                    component += " 新投送需要管理员权限。";
                return WithChannels(mode, scheduled, component, package);
            }
            catch (System.Exception error)
            {
                App.AppendErrorLog("InspectScheduledDeployment", error);
                return WithChannels(mode, EngineState.Error, "计划任务组件状态无法确认，请在设置中重新检测。", "");
            }
        }
        try
        {
            var state = AgentSync.Inspect(out var detail, out var versions);
            if (!SystemLauncher.IsElevated && state is EngineState.Ready or EngineState.ChannelDown)
                detail += " 新投送需要管理员权限。";
            return WithChannels(mode, state, detail, versions);
        }
        catch (System.Exception error)
        {
            App.AppendErrorLog("InspectServiceDeployment", error);
            return WithChannels(mode, EngineState.Error, "Windows 服务组件状态无法确认，请在设置中重新检测。", "");
        }
    }

    private static AgentDeliveryStatus WithChannels(AgentDeliveryMode mode, EngineState state, string component, string versions)
    {
        DeliveryChannelSummary? channels = null;
        DeliveryChannelSummary? lan = null;
        var config = App.Config;
        try { channels = AgentDeliveryChannels.Inspect(mode, config); }
        catch (System.Exception error) { App.AppendErrorLog("ReadDeliveryChannels", error); }
        try { lan = AgentDeliveryChannels.InspectPairedLan(config); }
        catch (System.Exception error) { App.AppendErrorLog("ReadLanDeliveryChannels", error); }

        string detail = channels is { } local
            ? $"当前实例本机 {local.Online}/{local.Total} 个账号的命令通道已连接，{local.Waiting} 个等待，{local.Disconnected} 个已断开。"
            : "当前实例的本机命令通道覆盖待确认。";
        if (lan is { Total: > 0 } paired)
            detail += $"\n局域网手动代理 {paired.Online}/{paired.Total} 已配对账号在线，{paired.Waiting} 个等待连接。";
        return new(state, detail + "\n" + component, versions) { Channels = channels, LanChannels = lan };
    }

    internal (string Color, string Title) Presentation(AgentDeliveryMode mode)
    {
        var (color, title) = LocalPresentation(mode);
        if (LanChannels is { Total: > 0 } lan)
            title = $"本机{title} · 局域网手动 {lan.Online}/{lan.Total}";
        return (color, title);
    }

    private (string Color, string Title) LocalPresentation(AgentDeliveryMode mode)
    {
        string coverage = Channels is { } local ? $" {local.Online}/{local.Total}" : " · 通道待确认";
        if (mode == AgentDeliveryMode.WindowsService)
        {
            if (State is EngineState.Ready or EngineState.ChannelDown && !SystemLauncher.IsElevated)
                return ("AmberBrush", "Windows 服务已安装 · 需要管理员权限" + coverage);
            if (State is not (EngineState.Ready or EngineState.ChannelDown))
            {
                var (color, title) = State switch
                {
                    EngineState.NotInstalled => ("AmberBrush", "Windows 服务待安装"),
                    EngineState.NotRunning => ("AmberBrush", "Windows 服务未运行"),
                    EngineState.AgentNeedsUpdate => ("AmberBrush", "注入代理待更新"),
                    EngineState.ServiceNeedsUpdate => ("AmberBrush", "Windows 服务待更新"),
                    EngineState.ComponentsNeedUpdate => ("AmberBrush", "服务与代理待更新"),
                    EngineState.Error when !SystemLauncher.IsElevated => ("AmberBrush", "Windows 服务尚未确认"),
                    _ => ("RoseBrush", "Windows 服务不可用"),
                };
                return (color, title + coverage);
            }
        }
        string name = mode switch
        {
            AgentDeliveryMode.WindowsService => "Windows 服务",
            AgentDeliveryMode.SystemTask => "计划任务",
            _ => "手动代理",
        };
        if (Channels is not { } channels) return ("TextMuted", name + coverage);
        if (channels.Total == 0)
            return ("TextMuted", name + (mode == AgentDeliveryMode.WindowsService ? "就绪" : "未投送") + coverage);
        if (channels.Online == channels.Total) return ("MintBrush", name + "已连接" + coverage);
        if (channels.Online > 0) return ("AmberBrush", name + "部分在线" + coverage);
        if (channels.Disconnected > 0) return ("RoseBrush", name + "通道已断开" + coverage);
        return ("AmberBrush", name + "等待连接" + coverage);
    }
}
