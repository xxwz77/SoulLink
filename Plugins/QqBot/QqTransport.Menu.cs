using System.IO;
using System.Globalization;
using System.Net.Http;
using System.Text.Json.Nodes;

namespace SoulLink.Plugins.QqBot;

internal enum QqShortcutScope { Global, Session, PrimarySession }

internal sealed partial class QqTransport
{
    private const string MenuPath = "v2/menu";
    private const string ShortcutMenuName = "⚙SoulLink";
    private const string LegacyMenuName = "SoulLink";
    private const string SessionPickerName = "选会话";
    private const string LogoffConfirmName = "确认注销";
    private const string CurrentSessionName = "当前会话";
    private const int MaxMenuItems = 10;
    private const int MaxSubMenuItems = 5;

    private static readonly (string Name, string Command)[] GlobalShortcuts =
    [
        ("📷 截图", "截图"),
        ("⚡ 快捷动作", "动作列表"),
        ("▶ 启动RDP", "启动RDP"),
        ("⏻ 注销RDP", "注销RDP"),
        ("🔁 重启RDP", "重启RDP"),
    ];
    private static readonly (string Name, string Command)[] SessionShortcuts =
    [
        ("📷 截图", "截图"),
        ("⚡ 快捷动作", "动作列表"),
        ("▶ 启动本会话", "启动本会话"),
        ("⏻ 注销本会话", "注销本会话"),
        ("🔁 重启本会话", "重启本会话"),
    ];
    private static readonly (string Name, string Command)[] PrimaryShortcuts =
    [
        ("🖥 当前会话", "当前会话"),
        ("📷 截图", "截图"),
        ("⚡ 快捷动作", "动作列表"),
        ("👤 我的ID", "我的ID"),
    ];
    private static readonly (string Name, string Command)[] LegacyShortcuts =
    [
        ("我的ID", "我的ID"), ("会话状态", "状态"), ("当前会话", "当前会话"), ("截图", "截图"),
        ("快捷动作", "动作列表"), ("启动RDP", "启动RDP"), ("注销RDP", "注销RDP"),
        ("启动本会话", "启动本会话"), ("注销本会话", "注销本会话"),
        ("🔀 选择会话", "选择会话"),
        ("✔ 确认注销", "确认注销"),
        ("🖥 当前会话", "当前会话"),
    ];
    private static readonly (string Name, string Command)[] SessionPickerShortcuts =
    [
        ("会话列表", "会话列表"), ("选择第1项", "选择第1项"), ("选择第2项", "选择第2项"),
        ("下一页", "会话下一页"), ("确认选择", "确认选择"),
    ];
    private static readonly (string Name, string Command)[] KnownShortcuts =
        GlobalShortcuts.Union(SessionShortcuts).Union(PrimaryShortcuts).Union(LegacyShortcuts).ToArray();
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
            var merged = MergeShortcutMenus(items, shortcuts, scope);
            if (merged == null) return false;

            // QQ publishes the whole menu, so recheck it after building the merge.
            var current = await GetMenuAsync(lifetime.Token, authorized).ConfigureAwait(false);
            if (current.Version != version || !JsonNode.DeepEquals(items, current.Items))
                throw new InvalidOperationException("QQ 菜单在同步期间已更改，请重新同步。");
            using var result = await ApiAsync(HttpMethod.Put, MenuPath, new { menu = new { items = merged } },
                "同步 QQ 快捷菜单", lifetime.Token, authorized, retryUnauthorized: false).ConfigureAwait(false);
            var saved = await GetMenuAsync(lifetime.Token, authorized).ConfigureAwait(false);
            if (MergeShortcutMenus(saved.Items, shortcuts, scope) != null)
                throw new InvalidDataException("QQ 已接收菜单设置，但回读时尚未看到对应按钮。可点击重试。");
            return true;
        }
        finally { _menuGate.Release(); }
    }

    private static JsonArray? MergeShortcutMenus(JsonArray original, (string Name, string Command)[] shortcuts, QqShortcutScope scope)
    {
        var items = MergeShortcutMenu(original, shortcuts) ?? original.DeepClone().AsArray();
        var select = (SessionPickerName, "选择会话");
        bool RecognizedPicker(JsonObject item) => IsShortcut(item, select) ||
            Text(item, "type") == "menu" && item["sub_menu_items"] is JsonArray entries
            && entries.Count == SessionPickerShortcuts.Length
            && SessionPickerShortcuts.All(button => entries.Count(entry => IsShortcut(entry, button)) == 1);
        var confirm = (LogoffConfirmName, "确认注销");
        var currentSession = (CurrentSessionName, "当前会话");
        MergeExtra(Shortcut(confirm), false, item => IsShortcut(item, confirm));
        if (scope == QqShortcutScope.Global)
        {
            MergeExtra(Shortcut(currentSession), false, item => IsShortcut(item, currentSession));
            MergeExtra(Shortcut(select), true, RecognizedPicker);
        }
        else
        {
            MergeExtra(Shortcut(select), false, RecognizedPicker);
            MergeExtra(Shortcut(currentSession), scope == QqShortcutScope.Session, item => IsShortcut(item, currentSession));
        }
        return JsonNode.DeepEquals(original, items) ? null : items;

        void MergeExtra(JsonObject desired, bool required, Func<JsonObject, bool> recognized)
        {
            var matches = items.Where(item => Name(item) == Name(desired)).ToArray();
            if (matches.Length == 0)
            {
                if (!required) return;
                if (items.Count >= MaxMenuItems) throw new InvalidOperationException("QQ 一级菜单已满 10 项，请整理现有菜单后重试。");
                items.Add(desired);
                return;
            }
            if (matches is not [JsonObject current] || !recognized(current))
            {
                if (required) throw Conflict();
                return;
            }
            if (!required) items.Remove(current);
            else if (Text(current, "type") != Text(desired, "type")) items[items.IndexOf(current)] = desired;
        }
    }

    private async Task<(ulong? Version, JsonArray Items)> GetMenuAsync(CancellationToken ct, Func<bool>? authorized)
    {
        using var result = await ApiAsync(HttpMethod.Get, MenuPath, null, "读取 QQ 快捷菜单", ct, authorized).ConfigureAwait(false);
        if (JsonNode.Parse(result.RootElement.GetRawText()) is not JsonObject response)
            throw new InvalidDataException("QQ 返回的菜单格式无效。");
        ulong? version = null;
        if (response.TryGetPropertyValue("version", out var value))
        {
            if (value is not JsonValue || !ulong.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                throw new InvalidDataException("QQ 返回的菜单版本无效。");
            version = number;
        }
        if (response["menu"] is not { } content)
        {
            if (version == 0) return (version, []);
            throw new InvalidDataException("QQ 未返回现有菜单内容，请重新同步。");
        }
        // A newly created bot returns an explicit empty menu object and omits the default version.
        if (content is JsonObject { Count: 0 } && version is null or 0) return (version, []);
        if (content is not JsonObject menu || menu["items"] is not JsonArray items ||
            items.Any(item => Name(item) == null))
            throw new InvalidDataException("QQ 返回的菜单内容无效。");
        return (version, items);
    }

    private static JsonArray? MergeShortcutMenu(JsonArray original, (string Name, string Command)[] shortcuts)
    {
        var items = original.DeepClone().AsArray();
        var matches = items.Where(item => string.Equals(Name(item), ShortcutMenuName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Name(item), LegacyMenuName, StringComparison.OrdinalIgnoreCase)).ToArray();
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
            if (found is [JsonObject item] && IsShortcut(item, shortcut))
                managed.Add(shortcut.Name, item);
            else if (shortcuts.Contains(shortcut)) throw Conflict();
        }
        if (managed.Count == 0) throw Conflict();
        var desiredNames = shortcuts.Select(shortcut => shortcut.Name).ToHashSet(StringComparer.Ordinal);
        var removed = managed.Where(pair => !desiredNames.Contains(pair.Key)).Select(pair => pair.Value).ToArray();
        var missing = shortcuts.Where(shortcut => !managed.ContainsKey(shortcut.Name)).ToArray();
        if (missing.Length == 0 && removed.Length == 0 && Name(group) == ShortcutMenuName) return null;
        if (children.Count - removed.Length + missing.Length > MaxSubMenuItems)
            throw new InvalidOperationException("QQ 的 SoulLink 子菜单最多 5 项，请整理现有菜单后重试。");
        foreach (var item in removed) children.Remove(item);
        foreach (var shortcut in missing) children.Add(Shortcut(shortcut));
        group["name"] = ShortcutMenuName;
        return items;
    }

    private static JsonObject Shortcut((string Name, string Command) button) =>
        new() { ["name"] = button.Name, ["type"] = "send_message", ["send_message"] = button.Command };

    private static bool IsShortcut(JsonNode? item, (string Name, string Command) button) =>
        item is JsonObject option && Name(option) == button.Name && Text(option, "type") == "send_message"
        && Text(option, "send_message")?.Trim().TrimStart('/').Trim() == button.Command;

    private static InvalidOperationException Conflict() => new("QQ 已有同名的 SoulLink 菜单或快捷按钮，请检查现有配置。");
    private static string? Name(JsonNode? item) => item is JsonObject option && Text(option, "name") is { Length: > 0 } name ? name : null;
    private static string? Text(JsonObject item, string property) =>
        item[property] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
