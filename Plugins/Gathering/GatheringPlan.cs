using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SoulLink.Plugins.Gathering;

internal enum GatheringCombat { Route, FillEmptyTargets }
internal enum GatheringPickup { Route, InteractAtTargets }
internal enum GatheringTravel { Route, Walk, Run, Dash }

internal sealed record GatheringPlan(Guid Id, string Name, string AccountId, string Uid, string RoutePath,
    decimal CooldownHours = 24, GatheringCombat Combat = GatheringCombat.Route,
    GatheringPickup Pickup = GatheringPickup.Route, GatheringTravel Travel = GatheringTravel.Route,
    DateTimeOffset? LastCompletedAt = null)
{
    internal DateTimeOffset? AvailableAt => LastCompletedAt?.AddHours((double)CooldownHours);

    internal bool IsDue(DateTimeOffset now) => AvailableAt is not { } at || at <= now;

    internal bool SameRoute(GatheringPlan other) => AccountId == other.AccountId && Uid == other.Uid &&
        StringComparer.OrdinalIgnoreCase.Equals(RoutePath, other.RoutePath);

    internal GatheringPlan Validate()
    {
        if (Id == Guid.Empty || Name is not { Length: > 0 and <= 80 } || Name.Any(char.IsControl) ||
            AccountId is not { Length: > 0 and <= 128 } || AccountId.Any(char.IsControl) ||
            Uid is not { Length: 9 or 10 } || Uid[0] == '0' || !Uid.All(char.IsAsciiDigit) ||
            CooldownHours is < 0 or > 720 || !Enum.IsDefined(Combat) || !Enum.IsDefined(Pickup) || !Enum.IsDefined(Travel) ||
            LastCompletedAt > DateTimeOffset.MaxValue.AddDays(-31))
            throw new InvalidDataException("请输入有效的任务名称、会话、游戏 UID 和冷却时间。冷却可填 0 到 720 小时。");
        if (string.IsNullOrWhiteSpace(RoutePath) || RoutePath.Length > 32767 || RoutePath.Any(char.IsControl) ||
            !Path.IsPathFullyQualified(RoutePath) || RoutePath.StartsWith(@"\\", StringComparison.Ordinal) ||
            !Path.GetExtension(RoutePath).Equals(".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择本机的 BetterGI 路线 JSON。");
        return this with { RoutePath = Path.GetFullPath(RoutePath) };
    }

    internal static bool TryCooldown(string text, out decimal hours) =>
        (decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out hours) ||
            decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out hours)) && hours is >= 0 and <= 720;
}

internal static class GatheringRoute
{
    internal const int MaximumBytes = 4 * 1024 * 1024;
    private const string BasicCombat = "通用 attack(0.18),keypress(E),wait(0.45)";
    private const string Pickup = "通用 wait(0.20),keypress(F)";

    internal static async Task<byte[]> PrepareAsync(GatheringPlan plan, CancellationToken ct)
    {
        string path = plan.Validate().RoutePath;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        if (stream.Length is <= 0 or > MaximumBytes)
            throw new InvalidDataException("路线应为不超过 4 MB 的 JSON 文件。");
        byte[] bytes = new byte[stream.Length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return Prepare(bytes, plan);
    }

    internal static byte[] Prepare(byte[] bytes, GatheringPlan plan)
    {
        if (bytes.Length is <= 0 or > MaximumBytes) throw new InvalidDataException("路线超过执行器大小限制。");
        var data = bytes.AsSpan();
        if (data.StartsWith(System.Text.Encoding.UTF8.Preamble)) data = data[3..];
        var root = JsonNode.Parse(data, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (root is not JsonObject doc || doc["info"] is not JsonObject || doc["positions"] is not JsonArray { Count: > 0 } positions)
            throw new InvalidDataException("路线 JSON 缺少 info 或 positions。");

        bool edited = false;
        var ids = new HashSet<int>();
        foreach (var entry in positions)
        {
            if (entry is not JsonObject point || point["id"] is not JsonValue id || !id.TryGetValue(out int number) || number <= 0 ||
                !ids.Add(number) || !Finite(point["x"]) || !Finite(point["y"]))
                throw new InvalidDataException("路线含无效或重复的节点。");
            if (Text(point, "type") is not ("path" or "target") ||
                Text(point, "move_mode") is not ("walk" or "run" or "dash") ||
                Text(point, "action") is not ("" or "combat_script") || RawText(point, "action_params") is not { } original ||
                Text(point, "sync_point_id") != "" || point["point_ext_params"] is not null ||
                point["locked"] is JsonNode locked && locked.GetValueKind() != JsonValueKind.False)
                continue;

            string type = Text(point, "type")!, action = Text(point, "action")!;
            if (action.Length == 0 && !string.IsNullOrWhiteSpace(original)) continue;

            if (plan.Travel != GatheringTravel.Route && type == "path" && action.Length == 0)
            {
                point["move_mode"] = plan.Travel.ToString().ToLowerInvariant();
                edited = true;
            }
            if (type != "target") continue;

            bool battle = action.Length == 0 && plan.Combat == GatheringCombat.FillEmptyTargets;
            bool pickup = plan.Pickup == GatheringPickup.InteractAtTargets;
            if (!battle && !pickup) continue;
            string commands = battle ? BasicCombat : original;
            if (pickup) commands = commands.Length == 0 ? Pickup : commands + "\n" + Pickup;
            point["action"] = "combat_script";
            point["action_params"] = commands;
            edited = true;
        }

        if (!edited) return bytes;
        byte[] prepared = JsonSerializer.SerializeToUtf8Bytes(doc);
        if (prepared.Length > MaximumBytes) throw new InvalidDataException("应用采集设置后的路线超过执行器大小限制。");
        return prepared;
    }

    private static bool Finite(JsonNode? value) => value is JsonValue number && number.TryGetValue(out double n) && double.IsFinite(n);

    private static string? Text(JsonObject node, string name) => RawText(node, name)?.Trim();

    private static string? RawText(JsonObject node, string name) => node[name] switch
    {
        null => "",
        JsonValue item when item.TryGetValue(out string? text) => text ?? "",
        _ => null,
    };
}
