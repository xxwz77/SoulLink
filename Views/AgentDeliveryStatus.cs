using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

internal readonly record struct AgentDeliveryStatus(EngineState State, string Detail, string Versions)
{
    internal static AgentDeliveryStatus Inspect(AgentDeliveryMode mode)
    {
        if (mode == AgentDeliveryMode.Manual)
            return new(EngineState.NotRunning, "请在目标 Windows 账户的桌面启动 SoulLink.Agent.exe。", "");
        var state = mode == AgentDeliveryMode.SystemTask
            ? SystemLauncher.InspectScheduledDeployment(out var detail, out var versions)
            : AgentSync.Inspect(out detail, out versions);
        return new(state, detail, versions);
    }

    internal (string Color, string Title) Presentation(AgentDeliveryMode mode)
    {
        if (mode == AgentDeliveryMode.Manual) return ("TextMuted", "手动代理模式");
        if (mode == AgentDeliveryMode.SystemTask)
            return State switch
            {
                EngineState.Ready => ("MintBrush", "SYSTEM 计划任务就绪"),
                EngineState.ChannelDown => ("AmberBrush", "计划任务投送通道未建立"),
                EngineState.NotInstalled or EngineState.NotRunning or EngineState.AgentNeedsUpdate or
                    EngineState.ServiceNeedsUpdate or EngineState.ComponentsNeedUpdate => ("AmberBrush", "计划任务投送待修复"),
                _ => ("RoseBrush", "计划任务投送不可用"),
            };
        if (State is EngineState.Ready or EngineState.ChannelDown && !SystemLauncher.IsElevated)
            return ("AmberBrush", "Windows 服务已安装 · 需要管理员权限");
        return State switch
        {
            EngineState.Ready => ("MintBrush", "Windows 服务就绪"),
            EngineState.NotInstalled => ("AmberBrush", "Windows 服务待安装"),
            EngineState.NotRunning => ("AmberBrush", "Windows 服务未运行"),
            EngineState.AgentNeedsUpdate => ("AmberBrush", "注入代理待更新"),
            EngineState.ServiceNeedsUpdate => ("AmberBrush", "Windows 服务待更新"),
            EngineState.ComponentsNeedUpdate => ("AmberBrush", "服务与代理待更新"),
            EngineState.ChannelDown => ("AmberBrush", "服务运行中 · 投送通道未建立"),
            EngineState.Error when !SystemLauncher.IsElevated => ("AmberBrush", "Windows 服务尚未确认"),
            _ => ("RoseBrush", "Windows 服务不可用"),
        };
    }
}
