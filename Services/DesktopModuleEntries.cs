using System;
using System.Collections.Generic;
using System.Linq;
using SoulLink.ModuleSdk;

namespace SoulLink.Services;

internal enum DesktopModuleDestination
{
    Repository, BetterGiTrust, Messages, Miyoushe, HoYoLab, Lobby, CoopDogfood, RouteUpdate, RouteUpload, BgiJsRepository, RdpFileDrop,
}

internal sealed record DesktopModuleEntryInfo(string Purpose, string[] Locations, bool OpensSettingsDirectly, bool CanNavigate);

internal static class DesktopModuleEntries
{
    private sealed record Entry(DesktopModuleDestination Destination, string? Purpose, string[] Locations,
        bool OpensSettingsDirectly = false);

    private static readonly IReadOnlyDictionary<string, Entry> Integrated = new Dictionary<string, Entry>(StringComparer.Ordinal)
    {
        [DesktopPlugins.MojanId] = new(DesktopModuleDestination.Lobby,
            "在联机大厅查看队友、安排发车和挂机占位。", ["左侧栏 → 联机大厅 → 莫酱-联机狗粮"]),
        [DesktopPlugins.CoopDogfoodId] = new(DesktopModuleDestination.CoopDogfood,
            null,
            ["左侧栏 → 联机大厅 → SoulLink-联机狗粮", "选择 Windows 会话 → 角色与配置组、联机控制或狗粮排程"]),
        [DesktopPlugins.RouteUpdateId] = new(DesktopModuleDestination.RouteUpdate,
            "按会话订阅 BetterGI 路线、查看更新日期和回退版本。获得路线上传权限后可在这里发布。",
            ["左侧栏 → 更新 → 路线仓库"]),
        [DesktopPlugins.RouteUploadId] = new(DesktopModuleDestination.RouteUpload,
            "将路线 ZIP 或文件夹发布到路线仓库。显示和发布需要管理员授予权限。",
            ["左侧栏 → 更新 → 路线仓库"]),
        [DesktopPlugins.BgiJsRepositoryId] = new(DesktopModuleDestination.BgiJsRepository,
            "按会话订阅 BetterGI 脚本、自动更新和回退版本。获得上传权限后可发布 ZIP 或文件夹。",
            ["左侧栏 → 更新 → BGI JS 仓库"]),
        [DesktopLocalSessions.HolderModuleId] = new(DesktopModuleDestination.Repository, null,
            ["左侧栏 → 茶包小号启动器 → 配对房间、选择本机账号并保存动作"], OpensSettingsDirectly: true),
        [DesktopPlugins.GameArchiveId] = new(DesktopModuleDestination.Repository,
            "按会话与 UID 分开管理角色、装备、祈愿和材料。可选择背包数据来源。",
            ["更多工具 → 游戏档案 → 选择会话与 UID", "背包管理 → 扫描档案 → 游戏档案"], OpensSettingsDirectly: true),
        [DesktopPlugins.BgiTaskEditId] = new(DesktopModuleDestination.Repository, null,
            ["左侧栏 → BGI 任务编辑 → 选择账号 → 一条龙、配置组或拾取名单", "网页 → BGI 任务编辑"],
            OpensSettingsDirectly: true),
        [MiyousheModules.DomesticId] = new(DesktopModuleDestination.Miyoushe,
            "绑定国服角色、管理自动签到和查看旅行札记。也会在概览和数据中心提供对应的摩拉数据。",
            ["左侧栏 → 米游社 → 米游社国服（只启用国服时直接显示）"], OpensSettingsDirectly: true),
        [MiyousheModules.OverseasId] = new(DesktopModuleDestination.HoYoLab,
            "绑定国际服角色、管理 HoYoLAB 签到和查看旅行札记。",
            ["左侧栏 → 米游社 → HoYoLAB 国际服（只启用国际服时直接显示）"], OpensSettingsDirectly: true),
        [BgiTrust.ModuleId] = new(DesktopModuleDestination.BetterGiTrust,
            "为指定会话设置查看或操作权限，选择有效期，并管理发出和收到的授信。",
            [], OpensSettingsDirectly: true),
        [MessageSubscriptions.ModuleId] = new(DesktopModuleDestination.Messages,
            "按会话订阅签到、任务和收益等事件，在 Android 通知栏接收提醒。部分主题随相关模块启用。",
            ["左侧栏 → 消息通知 → 消息订阅"], OpensSettingsDirectly: true),
        [MessageSubscriptions.QqId] = new(DesktopModuleDestination.Messages,
            "绑定 QQ 机器人及接收方，管理订阅通知和已授权的会话操作。截图和群内会话操作需要分别授权。",
            ["左侧栏 → 消息通知 → QQ 机器人"], OpensSettingsDirectly: true),
        [DesktopPlugins.PrimarySessionRemoteId] = new(DesktopModuleDestination.Repository,
            "从手机或网页查看和操作本机 Windows 主桌面。需要登录 SoulLink，并在本机主会话启用。",
            ["Android 总览 → 主用户远控／主用户直播", "网页会话列表 → 主会话",
                "模块仓库 → SoulLink拓展 → 主会话远控（状态与使用说明）"]),
        [ExperimentalModule.Id] = new(DesktopModuleDestination.Repository,
            "接收测试版推送并下载测试版。正式版下载和标有「实验性」的功能不受此开关影响。",
            ["主窗口版本号 → 软件更新"]),
        [ExperimentalModule.FreeRdpId] = new(DesktopModuleDestination.Repository,
            "按需安装 FreeRDP 标准和硬解客户端。启用 FreeRDP 后，可选择客户端和画面输出模式。",
            ["左侧栏 → 远程控制 → 用户配置 → RDP 客户端", "远程控制 → 已连接的 FreeRDP 画面 → 输出模式"]),
        [RdpFileDropModule.Id] = new(DesktopModuleDestination.RdpFileDrop,
            "从本机资源管理器拖入文件或文件夹到同机另一 Windows 账号的 RDP 会话。需要启用 RDP 文件拖放模块，并在通用设置打开拖放。",
            ["左侧栏 → 远程控制 → 通用设置 → 拖入文件到 RDP（实验性）"], OpensSettingsDirectly: true),
        ["time-calibration"] = new(DesktopModuleDestination.Repository,
            "选择授时源和校准计划，查看本机时间偏差及最近的校准结果。", [], OpensSettingsDirectly: true),
        ["bgi-anomaly"] = new(DesktopModuleDestination.Repository,
            "在指定 Windows 会话中识别自定义异常截图，并按规则执行鼠标和键盘动作。支持只识别的试测。",
            ["模块仓库 → BGI功能拓展 → 异常识别"], OpensSettingsDirectly: true),
        ["rdp-explorer"] = new(DesktopModuleDestination.Repository,
            "配置本机资源管理器与指定 RDP 会话之间的地址投送。", [], OpensSettingsDirectly: true),
    };

    internal static bool OpensSettingsDirectly(DesktopPluginInfo plugin) => !plugin.IsCommunity
        && (Integrated.GetValueOrDefault(plugin.Id)?.OpensSettingsDirectly ?? plugin.Category == "communications");

    internal static bool IsMoreToolsModule(string id) => id is DesktopPlugins.GameArchiveId or "route-studio";

    internal static bool UsesRepositoryCard(string id) => id is BgiTrust.ModuleId or "rdp-explorer" or "bgi-anomaly" or ExperimentalModule.FreeRdpId;

    internal static bool CanNavigate(DesktopPluginInfo plugin)
        => plugin.Running && (plugin.Id != RdpFileDropModule.Id || RdpFileDropModule.Current.SettingsAvailable);

    internal static DesktopModuleEntryInfo Describe(DesktopPluginInfo plugin)
    {
        var entry = plugin.IsCommunity ? null : Integrated.GetValueOrDefault(plugin.Id);
        string purpose = entry?.Purpose ?? plugin.Description ?? "模块未提供用途说明。";
        var group = DesktopPlugins.GroupFor(plugin.Id);
        string root = IsMoreToolsModule(group?.Id ?? plugin.Id) ? "更多工具" : "左侧栏";
        string[] routes = group != null
            ? [group.Id == plugin.Id ? $"{root} → {group.Name}" : $"{root} → {group.Name} → {plugin.Name}"]
            : entry?.Locations is { Length: > 0 } fixedLocations ? fixedLocations
            : IsMoreToolsModule(plugin.Id) ? [$"更多工具 → {plugin.Name}"]
            : [UsesRepositoryCard(plugin.Id) ? RepositoryLocation(plugin)
                : PlacementLabel(DesktopPlugins.ConfiguredEntranceSlot(plugin.Id)) ?? RepositoryLocation(plugin)];
        if (ModuleLayoutSettings.PinnedIds().Contains(plugin.Id, StringComparer.Ordinal) &&
            !routes.Contains("概览 → 常用模块", StringComparer.Ordinal))
            routes = [.. routes, "概览 → 常用模块（已固定）"];
        return new(purpose, routes, OpensSettingsDirectly(plugin), CanNavigate(plugin));
    }

    internal static DesktopModuleDestination Destination(string id) =>
        Integrated.TryGetValue(id, out var entry) ? entry.Destination : DesktopModuleDestination.Repository;

    private static string? PlacementLabel(string? slot) => slot switch
    {
        ModuleUiSlots.SidebarBeforeOverview => "左侧栏 → 概览前方",
        ModuleUiSlots.SidebarBeforeRemote => "左侧栏 → 远程控制前方",
        ModuleUiSlots.SidebarBeforeUpdate => "左侧栏 → 更新前方",
        ModuleUiSlots.SidebarBeforeCommand => "左侧栏 → 命令行前方",
        ModuleUiSlots.OverviewActions => "概览 → 常用模块",
        ModuleUiSlots.BgiUpdateActions => "更新 → BetterGI 更新（页面顶部）",
        ModuleUiSlots.SettingsActions => "设置（页面顶部）",
        _ => null,
    };

    // Previous signed releases of these official modules predate this
    // repository category. Never rewrite signed metadata on disk.
    internal static string? RepositoryCategory(DesktopPluginInfo plugin) =>
        plugin.Category is (null or "bgi") && plugin.Id is ("game-automation" or "gathering" or "coop-dogfood")
            ? "executor" : plugin.Category;

    private static string RepositoryLocation(DesktopPluginInfo plugin)
    {
        string? category = RepositoryCategory(plugin) switch
        {
            "executor" => "轻量执行器",
            "soullink" => "SoulLink拓展",
            "official-data" => "官方数据接口",
            "bgi" => "BGI功能拓展",
            "communications" => "第三方通讯",
            _ when plugin.Id is "rdp-explorer" or "time-calibration" => "SoulLink拓展",
            _ => null,
        };
        return category is null ? $"模块仓库 → {plugin.Name}" : $"模块仓库 → {category} → {plugin.Name}";
    }
}
