using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Plugins;

namespace SoulLink.Services;

public interface IFlowNotificationChannel : ISoulLinkDesktopPlugin
{
    bool SupportsFlowScreenshot { get; }
    Task<DesktopPluginOperationResult> SendFlowNotificationAsync(
        string accountId, string title, string body, byte[]? screenshot, CancellationToken cancellationToken);
}

internal static class FlowNotificationDispatcher
{
    internal static (string Id, string Name, bool SupportsScreenshot)[] Channels() => DesktopPlugins.Snapshot()
        .Where(item => item.Running)
        .Select(item => (item.Id, item.Name, Module: Channel(item.Id)))
        .Where(item => item.Module != null)
        .Select(item => (item.Id, item.Name, item.Module!.SupportsFlowScreenshot)).ToArray();

    private static IFlowNotificationChannel? Channel(string id) => DesktopPlugins.GetActive(id) as IFlowNotificationChannel;

    internal static Task<(bool ok, string msg)> SendAsync(string accountId, FlowNode node, IReadOnlyList<string> rawLines) =>
        DeliverAsync(accountId, node, rawLines, Channel, ModuleMessaging.CaptureAsync, RemoteLink.DesktopPluginAccountLifetime);

    internal static async Task<(bool ok, string msg)> DeliverAsync(string accountId, FlowNode node, IReadOnlyList<string> rawLines,
        Func<string, IFlowNotificationChannel?> resolve, Func<string, Func<bool>, CancellationToken, Task<byte[]>> capture,
        CancellationToken cancellationToken)
    {
        var ids = FlowNodeCatalog.ReadNotificationChannels(node.Get(FlowNodeCatalog.NotificationChannelsKey));
        bool wantImage = node.GetBool(FlowNodeCatalog.NotificationScreenshotKey, false);
        bool wantLog = node.GetBool(FlowNodeCatalog.NotificationRawLogKey, true);
        if (ids.Length == 0) return (false, "请选择通知渠道。");
        if (!wantImage && !wantLog) return (false, "请选择截图或 BGI 日志原文。");
        if (string.IsNullOrWhiteSpace(accountId)) return (false, "缺少目标会话。");
        if (cancellationToken.IsCancellationRequested) return (false, "通知已取消，或 SoulLink 账号尚未登录。");

        string body = wantLog ? string.Join("\n", rawLines) : "";
        var issues = new List<string>();
        if (wantLog && body.Length == 0)
            issues.Add("数据中心没有与本次触发匹配的 BGI 日志原文");
        var targets = ids.Select(id => (Id: id, Module: resolve(id))).ToArray();
        bool CanCapture() => !cancellationToken.IsCancellationRequested && targets.Any(target =>
            target.Module?.SupportsFlowScreenshot == true && ReferenceEquals(resolve(target.Id), target.Module));
        byte[]? image = null;
        if (wantImage && CanCapture())
        {
            try
            {
                image = await capture(accountId, CanCapture, cancellationToken).ConfigureAwait(false);
                if (image.Length == 0) image = null;
                if (image == null) issues.Add("目标会话未返回截图");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return (false, "通知已取消。"); }
            catch (Exception ex) { issues.Add($"目标会话截图失败（{ex.Message}）"); }
        }

        async Task<(bool Ok, string Status)> SendToAsync(string id, IFlowNotificationChannel? module)
        {
            if (module == null || !ReferenceEquals(resolve(id), module))
                return (false, $"{id} 未启用或需更新渠道模块");
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool incompatible = wantImage && !module.SupportsFlowScreenshot;
                var attachment = incompatible ? null : image;
                if (body.Length == 0 && attachment == null)
                    return (false, incompatible ? $"{id} 不支持截图，未发送" : $"{id} 无可发送内容");
                var result = await module.SendFlowNotificationAsync(accountId, "SoulLink 自动化通知", body, attachment, cancellationToken)
                    .ConfigureAwait(false);
                string detail = result.Ok ? "已发送" : result.Message;
                if (incompatible) detail += "（此渠道不支持截图）";
                return (result.Ok && !incompatible, $"{id} {detail}");
            }
            catch (OperationCanceledException) { return (false, $"{id} 已取消或超时"); }
            catch (Exception) { return (false, $"{id} 发送未确认，请查看渠道状态"); }
        }

        var results = await Task.WhenAll(targets.Select(target => SendToAsync(target.Id, target.Module))).ConfigureAwait(false);
        bool ok = issues.Count == 0 && results.All(result => result.Ok);
        return (ok, string.Join("；", issues.Concat(results.Select(result => result.Status))));
    }
}
