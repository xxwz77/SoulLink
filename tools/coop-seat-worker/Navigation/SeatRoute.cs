using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SoulLink.CoopSeat;

internal readonly record struct WorldPoint(double X, double Y)
{
    public double DistanceTo(WorldPoint other) => double.Hypot(X - other.X, Y - other.Y);
}

internal sealed record SeatWaypoint(int Id, WorldPoint Point, string Type, string Mode,
    string Action, string SyncPoint, int LandingDelay, IReadOnlyList<SeatCommand> Commands, bool DirectGlide = false)
{
    internal string? Strategy { get; init; }
}

internal readonly record struct SeatCommand(string Name, string Key = "", int A = 0, int B = 0);

internal static partial class SeatRoute
{
    private static readonly HashSet<string> MovementKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "W", "A", "S", "D", "E", "F", "Q", "R", "T", "SPACE", "SHIFT", "CTRL", "1", "2", "3", "4"
    };

    public static SeatWaypoint[] Read(string fullPath, string avatar)
    {
        if (!Path.IsPathFullyQualified(fullPath))
            throw new ArgumentException("路线必须使用绝对路径。", nameof(fullPath));

        var bytes = File.ReadAllBytes(fullPath);
        using var json = JsonDocument.Parse(bytes);
        if (json.RootElement.TryGetProperty("format", out _))
            return SoulRoute.Parse(bytes).Compile(avatar);
        return ReadBgi(json.RootElement, avatar, bytes);
    }

    internal static SeatWaypoint[] ReadBgi(JsonElement root, string avatar, byte[] bytes)
    {
        var info = root.GetProperty("info");
        var method = GetString(info, "map_match_method");
        if (GetString(info, "map_name") != "Teyvat" || method is not ("" or "SIFT"))
            throw new NotSupportedException("仅支持提瓦特地表 SIFT 路线。");

        avatar = avatar.Trim();
        if (avatar == "枫原万叶")
            avatar = "万叶";
        var ids = new HashSet<int>();
        var syncIds = new HashSet<string>(StringComparer.Ordinal);
        var points = new List<SeatWaypoint>();
        foreach (var item in root.GetProperty("positions").EnumerateArray())
        {
            var id = item.GetProperty("id").GetInt32();
            var point = new WorldPoint(item.GetProperty("x").GetDouble(), item.GetProperty("y").GetDouble());
            var type = GetString(item, "type");
            var mode = GetString(item, "move_mode");
            var action = GetString(item, "action");
            var parameters = GetString(item, "action_params");
            var sync = GetString(item, "sync_point_id");
            if (!ids.Add(id) || id <= 0 || !double.IsFinite(point.X) || !double.IsFinite(point.Y))
                throw new InvalidDataException($"路线节点 {id} 的编号或坐标无效。");
            if (type is not ("teleport" or "orientation" or "path" or "target") ||
                mode is not ("walk" or "run" or "dash" or "jump" or "climb" or "fly"))
                throw new NotSupportedException($"路线节点 {id} 的类型或移动方式不受支持。");
            if (type == "teleport" && (action is not ("" or "force_tp") || sync.Length > 0) ||
                type != "teleport" && action is not ("" or "log_output" or "stop_flying" or "combat_script"))
                throw new NotSupportedException($"路线节点 {id} 的动作 {action} 不受支持。");
            if (sync.Length > 0 && (!SyncPattern().IsMatch(sync) || !syncIds.Add(sync) || sync.StartsWith("tp_", StringComparison.Ordinal)))
                throw new InvalidDataException($"路线节点 {id} 的同步标识无效。");
            if (item.TryGetProperty("locked", out var locked) && locked.ValueKind == JsonValueKind.True)
                throw new NotSupportedException($"路线节点 {id} 使用了锁定行为。");

            var delay = 0;
            if (action == "stop_flying")
            {
                if (parameters.Length > 0 && (!int.TryParse(parameters, NumberStyles.None, CultureInfo.InvariantCulture, out delay) || delay > 10000))
                    throw new InvalidDataException($"路线节点 {id} 的落地等待无效。");
                if (mode != "fly" || type is not ("path" or "target"))
                    throw new NotSupportedException($"路线节点 {id} 要求仅在飞行途中收起风之翼。");
            }

            IReadOnlyList<SeatCommand> commands = action == "combat_script" ? Compile(parameters, avatar) : [];
            points.Add(new SeatWaypoint(id, point, type, mode, action, sync, delay, commands)
            {
                Strategy = action == "combat_script" && sync.StartsWith("fight_", StringComparison.Ordinal) &&
                    !parameters.StartsWith("wait(", StringComparison.Ordinal) ? parameters : null
            });
        }

        if (points.Count == 0 || points[0].Type != "teleport")
            throw new InvalidDataException("路线必须以传送点开始。");
        // This route goes directly from the island statue to the resort with no intervening
        // movement or synchronization. Keep the original IDs, actions and final destination.
        if (points is [{ Id: 1, Type: "teleport", Action: "" }, { Id: 2, Type: "teleport" }, ..] &&
            GuestScriptAssets.IsResortIntro(bytes))
            points.RemoveAt(0);
        // The route specifies the launch bearing and landing. Never substitute
        // the following ground target for either of these coordinates.
        if (points is [{ Type: "teleport" }, { Type: "orientation" },
            { Type: "path", Mode: "fly", Action: "stop_flying", SyncPoint: "" },
            { Type: "target", Mode: "dash", Action: "", SyncPoint: "" }, ..] &&
            GuestScriptAssets.IsHallGlide(bytes))
        {
            points[2] = points[2] with { DirectGlide = true };
        }
        return points.ToArray();
    }

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.GetString()?.Trim() ?? "" : "";

    internal static SeatCommand[] Compile(string script, string avatar)
    {
        var result = new List<SeatCommand>();
        // BGI path scripts are ordered. A bare instruction applies to the current
        // avatar. Only compile that avatar's lines, never switch for another line.
        var current = PotRoutes.AvatarKey(avatar);
        foreach (var line in script.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal)) continue;
            foreach (var part in line.Replace('，', ',').Replace('（', '(').Replace('）', ')')
                         .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var role = AvatarPattern().Match(part);
                if (role.Success && role.Value is not ("当前角色" or "通用" or "通用角色") &&
                    PotRoutes.AvatarKey(role.Value) != current) continue;
                result.AddRange(ReadCommands(part[role.Length..]));
                if (result.Count > 100) throw new InvalidDataException("路线单个动作的指令数过多。");
            }
        }
        return result.ToArray();
    }

    private static SeatCommand[] ReadCommands(string text)
    {
        var result = new List<SeatCommand>();
        int cursor = 0;
        while (cursor < text.Length)
        {
            var match = CommandPattern().Match(text, cursor);
            if (!match.Success || match.Index != cursor)
                throw new InvalidDataException("路线动作脚本语法无效。");
            var command = match.Groups[1].Value.ToLowerInvariant();
            var args = match.Groups[2].Success ? match.Groups[2].Value.Split(',', StringSplitOptions.TrimEntries) : [];
            result.Add(command switch
            {
                "wait" or "attack" when args.Length == 1 => new(command, A: Delay(args[0])),
                "keydown" or "keyup" or "keypress" when args.Length == 1 => new(command, Key(args[0])),
                "dash" when args.Length == 0 => new("click", "right"),
                "j" when args.Length == 0 => new("keypress", "SPACE"),
                "e" when args is ["hold"] => new("hold", "E", 1000),
                "e" when args.Length == 0 => new("keypress", "E"),
                "click" when args is ["left" or "right" or "middle"] => new("click", args[0]),
                "moveby" when args.Length == 2 => new(command, A: Offset(args[0]), B: Offset(args[1])),
                _ => throw new NotSupportedException($"路线动作 {command} 不受支持。"),
            });
            if (result.Count > 100)
                throw new InvalidDataException("路线单个动作的指令数过多。");
            cursor += match.Length;
        }
        if (result.Count == 0)
            throw new InvalidDataException("路线动作脚本为空。");
        return result.ToArray();
    }

    private static string Key(string text)
    {
        var key = text.ToUpperInvariant();
        if (key.StartsWith("VK_", StringComparison.Ordinal))
            key = key[3..];
        if (!MovementKeys.Contains(key))
            throw new NotSupportedException($"路线按键 {key} 不受支持。");
        return key;
    }

    private static int Delay(string text)
    {
        if (!double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) ||
            !double.IsFinite(seconds) || seconds is < 0 or > 10)
            throw new InvalidDataException("路线动作等待时间无效。");
        return (int)Math.Round(seconds * 1000);
    }

    private static int Offset(string text)
    {
        if (!int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var offset) || offset is < -4000 or > 4000)
            throw new InvalidDataException("路线鼠标偏移无效。");
        return offset;
    }

    [GeneratedRegex(@"^[\u3400-\u9fff]{1,12}(?=\s)", RegexOptions.CultureInvariant)]
    private static partial Regex AvatarPattern();

    [GeneratedRegex(@"\G\s*([a-z]+)(?:\(([^()]*)\))?\s*(?:,\s*(?=[a-z])|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CommandPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_]{1,40}$", RegexOptions.CultureInvariant)]
    private static partial Regex SyncPattern();
}
