using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SoulLink.Plugins.QqBot;

internal sealed partial class QqTransport
{
    private const string PanelPath = "v2/panels";
    private const int MaxPanelItems = 20;
    private const int MaxPanelPages = 20;
    private const string GroupPanelPrefix = "SoulLink group shortcuts v1:";
    private static readonly (string Command, string Description)[] GlobalGroupShortcuts =
    [
        ("我的ID", "查看机器人用户标识"),
        ("启动RDP", "选择需要启动的会话"),
        ("注销RDP", "选择会话并确认注销"),
    ];
    private static readonly (string Command, string Description)[] SessionGroupShortcuts =
    [
        GlobalGroupShortcuts[0],
        ("当前会话", "查看本机器人绑定的会话"),
        ("启动本会话", "启动本机器人绑定的会话"),
        ("注销本会话", "确认后注销本机器人绑定的会话"),
    ];
    private static readonly (string Command, string Description)[] PrimaryGroupShortcuts = [GlobalGroupShortcuts[0]];
    private static readonly (string Command, string Description)[] KnownGroupShortcuts =
        GlobalGroupShortcuts.Union(SessionGroupShortcuts).ToArray();

    internal async Task<bool> SyncGroupPanelAsync(string groupOpenId, CancellationToken ct, Func<bool>? authorized = null,
        QqShortcutScope scope = QqShortcutScope.Global)
    {
        if (!ValidOpenId(groupOpenId)) throw new ArgumentException("QQ 群标识无效。", nameof(groupOpenId));
        string remark = GroupPanelPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(groupOpenId)));
        using var lifetime = LinkLifetime(ct);
        var token = lifetime.Token;
        var shortcuts = scope switch
        {
            QqShortcutScope.Session => SessionGroupShortcuts,
            QqShortcutScope.PrimarySession => PrimaryGroupShortcuts,
            _ => GlobalGroupShortcuts,
        };
        await _menuGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string? panelId = await FindGroupPanelAsync(remark, token, authorized).ConfigureAwait(false);
            if (panelId == null)
            {
                var panel = new JsonObject { ["remark"] = remark, ["items"] = new JsonArray(shortcuts.Select(GroupShortcut).ToArray()) };
                using var result = await ApiAsync(HttpMethod.Post, PanelPath,
                    new { scope = "group", target_type = "specific", group_openids = new[] { groupOpenId }, panel },
                    "创建 QQ 群指令面板", token, authorized, retryUnauthorized: false).ConfigureAwait(false);
                if (!ValidOpenId(String(result.RootElement, "panel_id")))
                    throw new InvalidDataException("QQ 未返回指令面板编号，可重新同步确认。");
                return true;
            }

            var existing = await GetGroupPanelAsync(panelId, groupOpenId, remark, token, authorized).ConfigureAwait(false);
            var merged = MergeGroupPanel(existing.Panel, shortcuts);
            if (merged == null) return false;

            var latest = await GetGroupPanelAsync(panelId, groupOpenId, remark, token, authorized).ConfigureAwait(false);
            if (latest.Version != existing.Version || !JsonNode.DeepEquals(latest.Panel, existing.Panel))
                throw new InvalidOperationException("QQ 群指令面板在同步期间已更改，请重新同步。");
            using var update = await ApiAsync(HttpMethod.Put, PanelPath + "/" + panelId, new { panel = merged },
                "同步 QQ 群指令面板", token, authorized, retryUnauthorized: false).ConfigureAwait(false);
            if (Int(update.RootElement, "version") is not >= 0)
                throw new InvalidDataException("QQ 未返回指令面板版本，可重新同步确认。");
            return true;
        }
        finally { _menuGate.Release(); }
    }

    private async Task<string?> FindGroupPanelAsync(string remark, CancellationToken ct, Func<bool>? authorized)
    {
        string? found = null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string path = PanelPath + "?scope=group&limit=50";
        for (int page = 0; page < MaxPanelPages; page++)
        {
            using var result = await ApiAsync(HttpMethod.Get, path, null, "读取 QQ 群指令面板", ct, authorized).ConfigureAwait(false);
            var response = result.RootElement;
            if (Member(response, "records") is not { ValueKind: JsonValueKind.Array } records)
                throw new InvalidDataException("QQ 未返回完整的指令面板列表。");
            foreach (var record in records.EnumerateArray())
            {
                var panel = Member(record, "panel");
                if (String(panel, "remark") != remark) continue;
                string? id = String(record, "panel_id");
                if (found != null || !ValidOpenId(id) || String(record, "scope") != "group" || String(record, "target_type") != "specific")
                    throw new InvalidOperationException("QQ 已有冲突的 SoulLink 群指令面板，请核对现有配置。");
                found = id;
            }

            string? next = String(response, "next_cursor");
            var isEnd = Member(response, "is_end").ValueKind;
            if (isEnd == JsonValueKind.True && string.IsNullOrEmpty(next)) return found;
            if (isEnd != JsonValueKind.False || next is not { Length: > 0 and <= 512 } || !cursors.Add(next))
                throw new InvalidDataException("QQ 指令面板分页信息无效，未改动任何面板。");
            path = PanelPath + "?scope=group&limit=50&cursor=" + Uri.EscapeDataString(next);
        }
        throw new InvalidDataException("QQ 指令面板列表过多，请核对现有配置。");
    }

    private async Task<(int Version, JsonObject Panel)> GetGroupPanelAsync(string id, string group, string remark,
        CancellationToken ct, Func<bool>? authorized)
    {
        using var result = await ApiAsync(HttpMethod.Get, PanelPath + "/" + id, null,
            "读取 QQ 群指令面板详情", ct, authorized).ConfigureAwait(false);
        var response = result.RootElement;
        if (String(response, "panel_id") != id || String(response, "scope") != "group" || String(response, "target_type") != "specific"
            || Member(response, "group_openids") is not { ValueKind: JsonValueKind.Array } targets
            || targets.GetArrayLength() != 1 || targets[0].ValueKind != JsonValueKind.String || targets[0].GetString() != group)
            throw new InvalidOperationException("SoulLink 群指令面板的关联范围已变更，请在 QQ 开放平台检查。");
        var content = Member(response, "panel");
        if (String(content, "remark") != remark || Int(response, "version") is not { } version || version < 0 ||
            JsonNode.Parse(content.GetRawText()) is not JsonObject panel || panel["items"] is not JsonArray items || items.Any(item => Name(item) == null))
            throw new InvalidDataException("QQ 群指令面板的内容无法确认。");
        return (version, panel);
    }

    private static JsonObject? MergeGroupPanel(JsonObject original, (string Command, string Description)[] shortcuts)
    {
        var panel = original.DeepClone().AsObject();
        var items = panel["items"]!.AsArray();
        var missing = new List<(string Command, string Description)>();
        foreach (var command in shortcuts)
        {
            var found = items.Where(item => Name(item) == command.Command).ToArray();
            if (found.Length == 0) missing.Add(command);
            else if (found is not [JsonObject item] || Text(item, "type") != "command")
                throw new InvalidOperationException("QQ 群指令面板中已有同名元素，请检查现有配置。");
        }
        var retired = KnownGroupShortcuts.Except(shortcuts).ToArray();
        var removed = items.OfType<JsonObject>().Where(item => Text(item, "type") == "command" &&
            retired.Any(command => Name(item) == command.Command && Text(item, "desc") == command.Description)).ToArray();
        if (missing.Count == 0 && removed.Length == 0) return null;
        if (items.Count - removed.Length + missing.Count > MaxPanelItems)
            throw new InvalidOperationException("QQ 群指令面板最多 20 项，请整理现有面板后重试。");
        foreach (var item in removed) items.Remove(item);
        foreach (var command in missing) items.Add(GroupShortcut(command));
        return panel;
    }

    private static JsonObject GroupShortcut((string Command, string Description) command) =>
        new() { ["name"] = command.Command, ["type"] = "command", ["desc"] = command.Description };
}
