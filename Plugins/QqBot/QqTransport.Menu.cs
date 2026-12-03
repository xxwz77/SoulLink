using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;

namespace SoulLink.Plugins.QqBot;

internal enum QqShortcutScope { Global, Session, PrimarySession }

internal sealed partial class QqTransport
{
    private const string MenuPath = "v2/menu";
    private const string ShortcutMenuName = "SoulLink";
    private const int MaxMenuItems = 10;
    private const int MaxSubMenuItems = 5;

    private static readonly (string Name, string Command)[] GlobalShortcuts =
    [
        ("我的ID", "我的ID"),
        ("会话状态", "状态"),
        ("快捷动作", "动作列表"),
        ("启动RDP", "启动RDP"),
        ("注销RDP", "注销RDP"),
    ];
    private static readonly (string Name, string Command)[] SessionShortcuts =
    [
        ("我的ID", "我的ID"),
        ("当前会话", "当前会话"),
        ("快捷动作", "动作列表"),
        ("启动本会话", "启动本会话"),
        ("注销本会话", "注销本会话"),
    ];
    private static readonly (string Name, string Command)[] PrimaryShortcuts =
    [
        ("我的ID", "我的ID"),
        ("当前会话", "当前会话"),
        ("快捷动作", "动作列表"),
        ("截图", "截图"),
    ];
    private static readonly (string Name, string Command)[] KnownShortcuts =
        GlobalShortcuts.Union(SessionShortcuts).Union(PrimaryShortcuts).ToArray();
    private readonly SemaphoreSlim _menuGate = new(1);

    internal async Task<bool> SyncShortcutMenuAsync(CancellationToken ct, Func<bool>? authorized = null,
        QqShortcutScope scope = QqShortcutScope.Global)
    {
        using var lifetime = LinkLifetime(ct);
        await _menuGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            var (version, items) = await GetMenuAsync(lifetime.Token, authorized).ConfigureAwait(false);
            var shortcuts = scope switch
            {
                QqShortcutScope.Session => SessionShortcuts,
                QqShortcutScope.PrimarySession => PrimaryShortcuts,
                _ => GlobalShortcuts,
            };
            var merged = MergeShortcutMenu(items, shortcuts);
            if (merged == null) return false;

            // QQ publishes the whole menu, so recheck it after building the merge.
            var current = await GetMenuAsync(lifetime.Token, authorized).ConfigureAwait(false);
            if (current.Version != version || !JsonNode.DeepEquals(items, current.Items))
                throw new InvalidOperationException("QQ 菜单在同步期间已更改，请重新同步。");
            using var result = await ApiAsync(HttpMethod.Put, MenuPath, new { menu = new { items = merged } },
                "同步 QQ 快捷菜单", lifetime.Token, authorized, retryUnauthorized: false).ConfigureAwait(false);
            if (Int(result.RootElement, "version") is not >= 0)
                throw new InvalidDataException("QQ 接口未返回菜单版本，无法确认同步。");
            return true;
        }
        finally { _menuGate.Release(); }
    }

    private async Task<(int Version, JsonArray Items)> GetMenuAsync(CancellationToken ct, Func<bool>? authorized)
    {
        using var result = await ApiAsync(HttpMethod.Get, MenuPath, null, "读取 QQ 快捷菜单", ct, authorized).ConfigureAwait(false);
        if (Int(result.RootElement, "version") is not { } version || version < 0)
            throw new InvalidDataException("QQ 返回的菜单版本无效。");
        var response = JsonNode.Parse(result.RootElement.GetRawText()) as JsonObject;
        if (response == null) throw new InvalidDataException("QQ 返回的菜单格式无效。");
        if (response["menu"] == null || response["menu"] is JsonObject empty && empty.Count == 0)
        {
            if (version == 0) return (version, []);
            throw new InvalidDataException("QQ 未返回现有菜单内容，请重新同步。");
        }
        if (response["menu"] is not JsonObject menu || menu["items"] is not JsonArray items ||
            items.Any(item => Name(item) == null))
            throw new InvalidDataException("QQ 返回的菜单内容无效。");
        return (version, items);
    }

    private static JsonArray? MergeShortcutMenu(JsonArray original, (string Name, string Command)[] shortcuts)
    {
        var items = original.DeepClone().AsArray();
        var matches = items.Where(item => string.Equals(Name(item), ShortcutMenuName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0)
        {
            if (items.Count >= MaxMenuItems)
                throw new InvalidOperationException("QQ 一级菜单已满 10 项，请整理现有菜单后重试。");
            items.Add(new JsonObject
            {
                ["name"] = ShortcutMenuName, ["type"] = "menu",
                ["sub_menu_items"] = new JsonArray(shortcuts.Select(Shortcut).ToArray())
            });
            return items;
        }
        if (matches is not [JsonObject group] || Text(group, "type") != "menu" ||
            group["sub_menu_items"] is not JsonArray children || children.Any(item => Name(item) == null))
            throw Conflict();

        var managed = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var shortcut in KnownShortcuts)
        {
            var found = children.Where(item => Name(item) == shortcut.Name).ToArray();
            if (found.Length == 0) continue;
            if (found is [JsonObject item] && Text(item, "type") == "send_message" &&
                Text(item, "send_message")?.Trim().TrimStart('/').Trim() == shortcut.Command)
                managed.Add(shortcut.Name, item);
            else if (shortcuts.Contains(shortcut)) throw Conflict();
        }
        if (managed.Count == 0) throw Conflict();
        var desiredNames = shortcuts.Select(shortcut => shortcut.Name).ToHashSet(StringComparer.Ordinal);
        var removed = managed.Where(pair => !desiredNames.Contains(pair.Key)).Select(pair => pair.Value).ToArray();
        var missing = shortcuts.Where(shortcut => !managed.ContainsKey(shortcut.Name)).ToArray();
        if (missing.Length == 0 && removed.Length == 0) return null;
        if (children.Count - removed.Length + missing.Length > MaxSubMenuItems)
            throw new InvalidOperationException("QQ 的 SoulLink 子菜单最多 5 项，请整理现有菜单后重试。");
        foreach (var item in removed) children.Remove(item);
        foreach (var shortcut in missing) children.Add(Shortcut(shortcut));
        return items;
    }

    private static JsonObject Shortcut((string Name, string Command) button) =>
        new() { ["name"] = button.Name, ["type"] = "send_message", ["send_message"] = button.Command };

    private static InvalidOperationException Conflict() => new("QQ 已有同名的 SoulLink 菜单或快捷按钮，请检查现有配置。");
    private static string? Name(JsonNode? item) => item is JsonObject option && Text(option, "name") is { Length: > 0 } name ? name : null;
    private static string? Text(JsonObject item, string property) =>
        item[property] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
