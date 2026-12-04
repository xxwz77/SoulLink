using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class BgiTrustPage
{
    private sealed record LegacyGrant(string Id, string Target, string Caption, bool CanManage, bool? Logs);

    private async Task ReloadLegacyAsync(CancellationToken ct)
    {
        try
        {
            var result = await RemoteLink.TrustRequestAsync("list", null, ct);
            ct.ThrowIfCancellationRequested();
            var grants = result.GetProperty("grants").EnumerateArray().Select(ReadLegacyGrant)
                .Where(grant => RemoteLink.IsIdentifier(grant.Id)).ToArray();
            var outgoing = grants.Where(grant => grant.CanManage).ToArray();
            var incoming = grants.Where(grant => !grant.CanManage).ToArray();
            var oldOutgoing = (LegacyOutgoing.SelectedItem as LegacyGrant)?.Id;
            var oldIncoming = (LegacyIncoming.SelectedItem as LegacyGrant)?.Id;
            LegacyOutgoing.ItemsSource = outgoing;
            LegacyIncoming.ItemsSource = incoming;
            LegacyOutgoing.SelectedItem = outgoing.FirstOrDefault(grant => grant.Id == oldOutgoing) ?? outgoing.FirstOrDefault();
            LegacyIncoming.SelectedItem = incoming.FirstOrDefault(grant => grant.Id == oldIncoming) ?? incoming.FirstOrDefault();
            LegacyPanel.Visibility = grants.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            LegacyOutgoingPanel.Visibility = outgoing.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            LegacyIncomingPanel.Visibility = incoming.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            RefreshLegacyActions();
            if (grants.Length == 0) return;
            var jobs = await RemoteLink.TrustRequestAsync("jobs", null, ct);
            ct.ThrowIfCancellationRequested();
            LegacyStatus.Text = string.Join("\n", jobs.GetProperty("jobs").EnumerateArray().Take(3).Select(job =>
                $"BGI {String(job, "version")} · " + (String(job, "state") switch
                {
                    "queued" => "等待设备接收",
                    "running" => "更新中",
                    "expired" => "请求已过期",
                    _ => String(job, "message")
                })));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!ct.IsCancellationRequested && LegacyPanel.Visibility == Visibility.Visible)
                LegacyStatus.Text = "暂时无法刷新原有授信记录。";
        }
    }

    private static LegacyGrant ReadLegacyGrant(JsonElement grant)
    {
        bool canManage = grant.TryGetProperty("canManage", out var manage) && manage.ValueKind == JsonValueKind.True;
        bool? logs = grant.TryGetProperty("canDownloadLogs", out var allow) &&
            allow.ValueKind is JsonValueKind.True or JsonValueKind.False ? allow.GetBoolean() : null;
        var caption = string.Join(" · ", String(grant, canManage ? "username" : "owner"), String(grant, "deviceName"), String(grant, "label"));
        return new LegacyGrant(String(grant, "id"), String(grant, "target"), caption, canManage, logs);
    }

    private static string String(JsonElement element, string name) => element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private void RefreshLegacyActions()
    {
        var outgoing = LegacyOutgoing.SelectedItem as LegacyGrant;
        var incoming = LegacyIncoming.SelectedItem as LegacyGrant;
        LegacyLogsPermission.IsEnabled = outgoing?.Logs != null && outgoing.Target != "*";
        LegacyLogsPermission.Content = outgoing?.Logs == true ? "关闭日志下载" : "允许下载日志";
        LegacyLogActions.Visibility = incoming is { Logs: true, Target: not "*" } ? Visibility.Visible : Visibility.Collapsed;
        LegacyTarget.Visibility = incoming?.Target == "*" ? Visibility.Visible : Visibility.Collapsed;
    }

    private Task MutateLegacyAsync(string path, object body, string message) => RunAsync("正在处理原有 BGI 授信…", async ct =>
    {
        await RemoteLink.TrustRequestAsync(path, body, ct);
        await ReloadLegacyAsync(ct);
    }, message);

    private async void LegacyRevoke_Click(object sender, RoutedEventArgs e)
    {
        if (LegacyOutgoing.SelectedItem is LegacyGrant grant)
            await MutateLegacyAsync("revoke/" + grant.Id, new { }, "已撤销原有 BGI 授信。");
    }

    private async void LegacyLogPermission_Click(object sender, RoutedEventArgs e)
    {
        if (LegacyOutgoing.SelectedItem is LegacyGrant { Logs: bool allowed, Target: not "*" } grant)
            await MutateLegacyAsync("logs-permission/" + grant.Id, new { enabled = !allowed }, "已保存原有日志权限。");
    }

    private async void LegacyUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (LegacyIncoming.SelectedItem is not LegacyGrant grant) return;
        string target = grant.Target == "*" ? LegacyTarget.Text.Trim() : grant.Target;
        string version = LegacyVersion.Text.Trim(), url = LegacyUrl.Text.Trim();
        if (!IsTargetId(target) || version.Length == 0 || !Uri.TryCreate(url, UriKind.Absolute, out var address) ||
            address.Scheme != Uri.UriSchemeHttps || address.UserInfo.Length != 0 || address.Fragment.Length != 0)
        {
            ShowStatus("请填写目标会话、BGI 版本和有效的 HTTPS 安装包链接。", error: true);
            return;
        }
        await MutateLegacyAsync("request", new { grantId = grant.Id, target, version, url }, "已提交 BGI 更新请求。");
    }

    private async void LegacyDownloadLogs_Click(object sender, RoutedEventArgs e)
    {
        if (LegacyIncoming.SelectedItem is not LegacyGrant { Logs: true, Target: not "*" } grant ||
            LegacyLogDay.SelectedDate is not { } day) return;
        string date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await SaveLogsAsync(DateOnly.FromDateTime(day), (output, ct) => RemoteLink.TransferTrustLogAsync(
            $"logs/{grant.Id}/{Uri.EscapeDataString(grant.Target)}/{date}", output, false, ct));
    }
}
