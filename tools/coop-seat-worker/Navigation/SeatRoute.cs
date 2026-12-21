using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SoulLink.CoopSeat;

internal sealed record SeatWaypoint(int Id, WorldPoint Point, string Type, string Mode,
    string Action, string SyncPoint, int LandingDelay, IReadOnlyList<SeatCommand> Commands, bool DirectGlide = false)
{
    [System.Text.Json.Serialization.JsonInclude]
    internal string? Strategy { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    internal bool RetryMapOnMiss { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    internal string? RouteLog { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    internal bool LandingDelaySpecified { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    internal CurveHandles? Curve { get; init; }
    [System.Text.Json.Serialization.JsonInclude, System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal RouteCorridor? Corridor { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    internal string EditorLayer { get; init; } = "";
    // Display hints only. Neither field can insert a movement or an action.
    [System.Text.Json.Serialization.JsonInclude]
    internal string? SceneTitle { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    internal string? SceneTarget { get; init; }
    internal TravelInterruptProfile? TravelInterrupt { get; init; }
    internal bool MavuikaTravel { get; init; }

    internal AuthoredCurve? GroundPath(WorldPoint start, out CorridorPlan? corridor)
    {
        var curve = Curve == null ? null : new AuthoredCurve(start, Point, Curve);
        try { corridor = Corridor?.Plan(start, Point, curve); }
        catch (InvalidDataException error)
        {
            throw new InvalidDataException($"节点 {Id} · {error.Message}", error);
        }
        return corridor?.Path ?? curve;
    }
}

internal readonly record struct SeatCommand(string Name, string Key = "", int A = 0, int B = 0);

internal static partial class SeatRoute
{
    private static bool RetryOnMissingFix(JsonElement ext) =>
        ext.ValueKind == JsonValueKind.Object && ext.EnumerateObject().All(p => p.Name == "misidentification" ||
            (p.Name is "description" or "monster_tag" && p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() == "")) &&
        ext.TryGetProperty("misidentification", out var rule) && rule.ValueKind == JsonValueKind.Object &&
        rule.EnumerateObject().Count() == 3 && rule.TryGetProperty("type", out var kinds) &&
        kinds.ValueKind == JsonValueKind.Array && kinds.GetArrayLength() == 1 && kinds[0].ValueKind == JsonValueKind.String &&
        kinds[0].GetString() == "unrecognized" && rule.TryGetProperty("handling_mode", out var mode) &&
        mode.ValueKind == JsonValueKind.String && mode.GetString() == "mapRecognition" &&
        rule.TryGetProperty("arrival_time", out var delay) && delay.ValueKind == JsonValueKind.Number &&
        delay.TryGetInt32(out var ms) && ms == 0;

    private static readonly HashSet<string> MovementKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "W", "A", "S", "D", "E", "F", "Q", "R", "T", "SPACE", "SHIFT", "CTRL", "1", "2", "3", "4"
    };

    public static SeatWaypoint[] Read(string fullPath, string avatar)
    {
        if (!Path.IsPathFullyQualified(fullPath))
            throw new ArgumentException("路线必须使用绝对路径。", nameof(fullPath));

        if (ExecutionData.Route(fullPath) is { } edited)
            return WithPotMeetings(ReadFileRoute(edited, avatar, out _), edited);
        var bytes = File.ReadAllBytes(fullPath);
        if (SharedCompute.Current is { } shared)
            return shared.Route(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), avatar);
        return Parse(bytes, avatar);
    }

    internal static SeatWaypoint[] Parse(byte[] bytes, string avatar)
    {
        using var json = Document(bytes);
        if (json.RootElement.TryGetProperty("format", out _))
            return SoulRoute.Parse(bytes).Compile(avatar);
        return WithPotMeetings(ParseOriginal(json.RootElement, bytes, avatar, out _, null), bytes);
    }

    // The reviewed SL exports omit the multiplayer labels. Only the pot
    // snapshot/embedded route contract supplies them. Arbitrary BGI imports,
    // named path skills and explicit synchronisation stay untouched.
    internal static SeatWaypoint[] WithPotMeetings(SeatWaypoint[] nodes, byte[] bytes)
    {
        if (nodes.Any(n => n.SyncPoint.Length != 0) ||
            !PotRoutes.Hashes.ContainsValue(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))))
            return nodes;
        int fight = 0;
        for (int i = 0; i < nodes.Length; ++i)
            if (nodes[i] is { Type: "target", Action: "combat_script" } node)
                nodes[i] = node with { SyncPoint = "fight_" + ++fight };
        return nodes;
    }

    internal static JsonDocument Document(byte[] bytes)
    {
        // Preserve the original bytes for package/route identity checks.
        int start = bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? 3 : 0;
        return JsonDocument.Parse(bytes.AsMemory(start), new JsonDocumentOptions { AllowDuplicateProperties = false });
    }

    internal static void CheckFileMap(SeatWaypoint[] nodes, SeatTeleportCatalog catalog,
        IMapFeatures mini, CancellationToken ct, Action<int>? inspect = null)
    {
        bool underground = false;
        foreach (var node in nodes)
        {
            ct.ThrowIfCancellationRequested();
            inspect?.Invoke(node.Id);
            var at = node.Point;
            if (node.Type == "teleport")
            {
                var target = catalog.Resolve(at, node.Action == "force_tp");
                if (!SeatMapDrag.Regions.ContainsKey(target.Country))
                    throw new NotSupportedException($"节点 {node.Id} 的区域入口不受支持");
                at = target.Arrival;
                underground = target.Layer != null;
            }
            if (!underground && node.Type != "orientation" && !mini.ContainsFeatures(at))
                throw new NotSupportedException($"节点 {node.Id} 缺少地图特征");
        }
    }

    internal static SeatWaypoint[] ReadFileRoute(byte[] bytes, string avatar, out bool needsAvatar)
        => ParseFile(bytes, avatar, out needsAvatar, null);

    internal static SeatWaypoint[] ParseFile(byte[] bytes, string avatar, out bool needsAvatar, Action<int>? inspect)
    {
        using var document = Document(bytes);
        return ParseOriginal(document.RootElement, bytes, avatar, out needsAvatar, inspect);
    }

    private static SeatWaypoint[] ParseOriginal(JsonElement root, byte[] bytes, string avatar,
        out bool needsAvatar, Action<int>? inspect)
    {
        var nodes = ReadBgi(root, avatar, bytes, file: true, inspect: inspect);
        inspect?.Invoke(0);
        var scripts = root.GetProperty("positions").EnumerateArray().Where(item => GetString(item, "action") == "combat_script")
            .Select(item => GetString(item, "action_params")).ToArray();
        needsAvatar = scripts.Any(BgiScriptNeedsAvatar);
        if (needsAvatar && scripts.Any(s => BgiSwitchPattern().IsMatch(s)))
            throw new NotSupportedException("具名路线策略不能自行切换队伍槽位，否则后续角色无法核验。");
        return nodes;
    }

    internal static SeatWaypoint[] ReadBgi(JsonElement root, string avatar, byte[] bytes, bool collection = false,
        bool file = false, Action<int>? inspect = null)
    {
        var info = root.GetProperty("info");
        static string? Caption(JsonElement item, string property) =>
            item.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String &&
            v.GetString()?.Trim() is { Length: > 0 and <= 128 } s && !s.Any(char.IsControl) ? s : null;
        string? title = Caption(info, "name");
        var interrupt = file ? TravelInterruptProfile.Read(info) : null;
        var method = GetString(info, "map_match_method");
        var map = GetString(info, "map_name");
        if ((collection || file) && map.Length == 0) map = "Teyvat";
        if (map != "Teyvat" || method is not ("" or "SIFT"))
            throw new NotSupportedException("仅支持提瓦特地表 SIFT 路线。");
        if ((collection || file) && info.TryGetProperty("enable_monster_loot_split", out var split) && split.ValueKind != JsonValueKind.False)
            throw new NotSupportedException("不支持分离战斗拾取。");

        avatar = avatar.Trim();
        if (avatar == "枫原万叶")
            avatar = "万叶";
        var ids = new HashSet<int>();
        var syncIds = new HashSet<string>(StringComparer.Ordinal);
        var points = new List<SeatWaypoint>();
        foreach (var item in root.GetProperty("positions").EnumerateArray())
        {
            inspect?.Invoke(0);
            var id = item.GetProperty("id").GetInt32();
            inspect?.Invoke(id);
            var point = new WorldPoint(item.GetProperty("x").GetDouble(), item.GetProperty("y").GetDouble());
            var type = GetString(item, "type");
            var mode = GetString(item, "move_mode");
            var action = GetString(item, "action");
            var parameters = GetString(item, "action_params");
            var sync = GetString(item, "sync_point_id");
            bool retryMap = file && type is "path" or "target" &&
                item.TryGetProperty("point_ext_params", out var rule) && RetryOnMissingFix(rule);
            if (collection || file)
            {
                if (collection && sync.Length > 0 || item.TryGetProperty("point_ext_params", out var ext) && ext.ValueKind != JsonValueKind.Null && !retryMap)
                    throw new NotSupportedException($"路线节点 {id} 需要额外的同步或异常处理规则。");
                if (action is "" or "force_tp" && parameters.Length > 0)
                    throw new NotSupportedException($"路线节点 {id} 含无法解释的动作参数。");
                if (item.TryGetProperty("pickup_target_count", out var pickup) && pickup.ValueKind != JsonValueKind.Null)
                    throw new NotSupportedException($"路线节点 {id} 使用拾取达标和跳点规则。");
                if (item.TryGetProperty("locked", out var flag) && flag.ValueKind != JsonValueKind.False)
                    throw new NotSupportedException($"路线节点 {id} 使用了锁定行为。");
                var pixel = SeatMapFeatures.ImagePoint(point, 2048);
                if (pixel.X < 0 || pixel.Y < 0 || pixel.X >= 22 * 2048 || pixel.Y >= 19 * 2048)
                    throw new InvalidDataException($"路线节点 {id} 的坐标超出提瓦特范围。");
            }
            if (!ids.Add(id) || id <= 0 || !double.IsFinite(point.X) || !double.IsFinite(point.Y))
                throw new InvalidDataException($"路线节点 {id} 的编号或坐标无效。");
            if (type is not ("teleport" or "orientation" or "path" or "target") ||
                mode is not ("walk" or "run" or "dash" or "jump" or "climb" or "fly"))
                throw new NotSupportedException($"路线节点 {id} 的类型或移动方式不受支持。");
            bool ordinaryAction = action is "" or "log_output" or "stop_flying" or "combat_script";
            bool gather = file && (ElementAction(action) || action is "nahida_collect" or "pick_up_collect");
            bool importedAction = gather || file && action is ("fight" or "up_down_grab_leaf") || (collection || file) && action is ("pick_around" or "use_gadget");
            if (type == "teleport" ? action is not ("" or "force_tp") || sync.Length > 0 : !ordinaryAction && !importedAction)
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

            IReadOnlyList<SeatCommand> commands = action switch
            {
                "combat_script" => Compile(parameters, avatar, collection, file),
                _ when gather => GatherCommands(action, parameters, type),
                "fight" when type is "path" or "target" && parameters.Length==0 && sync.Length==0 => [new("bgi-fight")],
                "fight" => throw new NotSupportedException("战斗节点需要普通路径或目标点，使用当前会话战斗策略。"),
                "up_down_grab_leaf" when parameters is "" or "up" or "down" && sync.Length==0 =>
                    [new("bgi-leaf", A:parameters=="down" ? 1 : -1)],
                "up_down_grab_leaf" => throw new NotSupportedException("四叶印方向须为 up 或 down。"),
                "pick_around" or "use_gadget" => BgiAfterCommands(action, parameters, type),
                _ => []
            };
            if (action == "combat_script" && commands.Count == 0 &&
                (collection || file && !BgiScriptNeedsAvatar(parameters)))
                throw new NotSupportedException($"路线节点 {id} 没有可执行动作。");
            var layer = GetString(item, "soullink_layer");
            var previous = points.LastOrDefault();
            if (item.TryGetProperty("soullink_curve", out var handles) &&
                (previous == null || previous.Type == "orientation" || previous.EditorLayer != layer ||
                 type is not ("path" or "target") || mode is not ("walk" or "run" or "dash")))
                throw new NotSupportedException($"节点 {id} 的曲线仅支持同层地面移动。");
            item.TryGetProperty("soullink_bends", out var bends);
            var curve = CurveHandles.Parse(handles, bends, previous?.Point ?? default, point, id);
            points.Add(new SeatWaypoint(id, point, type, mode, action, sync, delay, commands)
            {
                RetryMapOnMiss = retryMap,
                Curve = curve,
                Corridor = RouteCorridor.Read(item, previous, point, id, type, mode, layer),
                EditorLayer = layer,
                SceneTitle = title,
                SceneTarget = Caption(item, "soullink_target") is { Length: <= 24 } label ? label : null,
                RouteLog = action == "log_output" ? BgiLog(parameters) : null,
                LandingDelaySpecified = action == "stop_flying" && parameters.Length > 0,
                Strategy = action == "combat_script" && (BgiScriptNeedsAvatar(parameters) ||
                    sync.StartsWith("fight_", StringComparison.Ordinal) && !parameters.StartsWith("wait(", StringComparison.Ordinal))
                    ? parameters : null
            });
        }

        inspect?.Invoke(0);
        if (points.Count == 0 || points[0].Type != "teleport")
            throw new InvalidDataException("路线必须以传送点开始。");
        if (file && info.TryGetProperty("soullink_travel", out var travel))
        {
            if (travel.ValueKind != JsonValueKind.String || travel.GetString() != "mavuika" || interrupt != null)
                throw new InvalidDataException("赶路方式无效或与主动打断配置冲突。");
            points[0] = points[0] with { MavuikaTravel = true };
        }
        if (interrupt != null)
        {
            if (interrupt.Key is "1" or "2" or "3" or "4" && points.Any(p => p.Action == "combat_script"))
                throw new NotSupportedException("切换赶路角色不能与简易策略共用一份路线。");
            points[0] = points[0] with { TravelInterrupt = interrupt };
        }
        // An orientation wait at the flight destination supplies an
        // explicit launch bearing. Derive the handoff from adjacent actions
        // only, independent of the route identity and position in the file.
        for (int i = 1; i + 1 < points.Count; i++)
        {
            if (points[i] is { Type: "path", Mode: "fly", Action: "stop_flying", SyncPoint: "" } flight &&
                points[i - 1] is { Type: "orientation", Commands: [{ Name: "wait" }] } face &&
                face.Point == flight.Point &&
                points[i + 1] is { Type: "target", Mode: "dash" or "walk" or "run", Action: "", SyncPoint: "" })
                points[i] = flight with { DirectGlide = true };
        }
        return points.ToArray();
    }

    private static string GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.GetString()?.Trim() ?? "" : "";

    internal static SeatCommand[] Compile(string script, string avatar, bool collection = false, bool file = false,
        IReadOnlySet<string>? team = null, bool fight = false)
    {
        var result = new List<SeatCommand>();
        // The route supplies the order. The verified local lineup only filters
        // membership. Never sort by slot or group two visits to the same actor.
        var current = PotRoutes.AvatarKey(avatar);
        HashSet<string> held = new(StringComparer.Ordinal);
        foreach (var line in script.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal)) continue;
            foreach (var part in line.Replace('，', ',').Replace('（', '(').Replace('）', ')')
                         .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var role = AvatarPattern().Match(part);
                if (role.Success && role.Value is not ("当前角色" or "通用" or "通用角色") &&
                    PotRoutes.AvatarKey(role.Value) != current)
                {
                    string target = PotRoutes.AvatarKey(role.Value);
                    if (team != null)
                    {
                        if (!team.Contains(target)) continue;
                        if (held.Count != 0) throw new NotSupportedException("简易策略切换角色前须先松开按键。");
                        result.Add(new("strategy-avatar", target));
                        current = target;
                    }
                    else
                    {
                        if (collection) throw new NotSupportedException($"采集动作需核对指定角色或切队，首个未匹配角色为{role.Value}。");
                        if (file)
                        {
                            var other = ReadCommands(part[role.Length..], true);
                            ValidateBgiSkillWait(other, target, allowUnknown: false);
                        }
                        continue;
                    }
                }
                var row = ReadCommands(part[role.Length..], collection || file, fight);
                if (collection || file) ValidateBgiSkillWait(row, current, allowUnknown: file);
                if ((collection || file) && row.Any(c => c.Name == "bgi-charge") &&
                    (current is "那维莱特" or "恰斯卡" or "桑多涅" || collection && current.Length == 0))
                    throw new NotSupportedException("重击动作需要已核验的角色，暂不支持需要特殊镜头控制的重击。");
                result.AddRange(row);
                if (team != null)
                    foreach (var command in row)
                    {
                        if (command.Name == "bgi-check" && held.Count!=0)
                            throw new NotSupportedException("检测战斗结束前须先松开按键。");
                        if (command.Name is "keydown" or "mousedown") held.Add(command.Key);
                        if (command.Name is "keyup" or "mouseup") held.Remove(command.Key);
                    }
                if (result.Count > 100) throw new InvalidDataException("路线单个动作的指令数过多。");
            }
        }
        if (fight && held.Count>0) throw new NotSupportedException("战斗策略收尾时仍有按键未松开。");
        if (collection || file) ValidateBgiSkillSequence(result);
        return result.ToArray();
    }

    private static SeatCommand[] ReadCommands(string text, bool collection, bool fight = false)
    {
        if (collection) text = text.TrimEnd().TrimEnd(',').TrimEnd();
        var result = new List<SeatCommand>();
        int cursor = 0;
        while (cursor < text.Length)
        {
            var match = CommandPattern().Match(text, cursor);
            if (!match.Success || match.Index != cursor)
                throw new InvalidDataException("路线动作脚本语法无效。");
            var command = match.Groups[1].Value.ToLowerInvariant();
            if (collection) command = command switch
            {
                "普攻" or "普通攻击" => "attack", "重击" => "charge", "after" or "等待" => "wait",
                "行走" => "walk", "冲刺" => "dash", "跳跃" => "jump", "完成" => "ready",
                "verticalscroll" => "scroll", _ => command
            };
            string arguments = match.Groups[2].Value;
            var args = string.IsNullOrWhiteSpace(arguments) ? [] : arguments.Split(',', StringSplitOptions.TrimEntries);
            result.Add((collection ? BgiScriptCommand(command, args) : null) ?? (command switch
            {
                "check" or "检测" when fight && args.Length == 0 => new("bgi-check"),
                "wait" or "attack" when args.Length == 1 => new(command, A: Delay(args[0])),
                "keydown" or "keyup" or "keypress" when args.Length == 1 => new(command, Key(args[0], collection)),
                "w" or "a" or "s" or "d" when collection && args.Length == 1 =>
                    new("hold", command.ToUpperInvariant(), Delay(args[0])),
                "dash" when args.Length == 0 => new("click", "right"),
                "j" when args.Length == 0 => new("keypress", "SPACE"),
                "e" when args is ["hold"] => new("hold", "E", 1000),
                "e" when args.Length == 0 => new("keypress", "E"),
                "click" when args is ["left" or "right" or "middle"] => new("click", args[0]),
                "moveby" when args.Length == 2 => new(command, A: Offset(args[0]), B: Offset(args[1])),
                _ => throw new NotSupportedException($"路线动作 {command} 不受支持。"),
            }));
            if (result.Count > 100)
                throw new InvalidDataException("路线单个动作的指令数过多。");
            cursor += match.Length;
        }
        if (result.Count == 0)
            throw new InvalidDataException("路线动作脚本为空。");
        return result.ToArray();
    }

    private static string Key(string text, bool collection)
    {
        var key = text.ToUpperInvariant();
        if (key.StartsWith("VK_", StringComparison.Ordinal))
            key = key[3..];
        if (collection)
        {
            if (key == "X") return key;
            key = key switch { "LCONTROL" or "CONTROL" => "CTRL", "LSHIFT" => "SHIFT", _ => key };
        }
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

    [GeneratedRegex(@"\G\s*([a-z\u3400-\u9fff]+)(?:\(([^()]*)\))?\s*(?:,\s*(?=[a-z\u3400-\u9fff])|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CommandPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_]{1,40}$", RegexOptions.CultureInvariant)]
    private static partial Regex SyncPattern();
}
