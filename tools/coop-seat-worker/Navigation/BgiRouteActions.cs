using System.Globalization;
using System.Text.RegularExpressions;

namespace SoulLink.CoopSeat;

internal static partial class SeatRoute
{
    private static bool BgiScriptNeedsAvatar(string script) => script
        .Split(['\r', '\n', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Where(s => !s.StartsWith('#') && !s.StartsWith("//", StringComparison.Ordinal))
        .Any(s => AvatarPattern().Match(s) is { Success: true, Value: not ("当前角色" or "通用" or "通用角色") } ||
            BgiChargePattern().IsMatch(s) || BgiWaitSkillPattern().IsMatch(s));

    // Timing and the ordinary hold behavior come from BGI's avatar data and
    // UseSkill. Extra mobility, toggles, or special camera macros are excluded.
    internal static int BgiSkillCooldown(string avatar, bool hold) => (PotRoutes.AvatarKey(avatar), hold) switch
    {
        ("万叶", _) => 9000,
        ("迪希雅" or "芙宁娜", false) => 20000,
        _ => 0
    };

    private static void ValidateBgiSkillWait(SeatCommand[] commands, string avatar, bool allowUnknown)
    {
        if (allowUnknown && avatar.Length == 0) return;
        if (commands.Any(c => c.Name == "bgi-skill-wait" && BgiSkillCooldown(avatar, c.A != 0) == 0))
            throw new NotSupportedException("等冷却后使用战技需要已核验的角色和已支持的冷却参数。");
    }

    private static void ValidateBgiSkillSequence(IEnumerable<SeatCommand> commands)
    {
        HashSet<string> movement = new(StringComparer.Ordinal);
        foreach (var command in commands)
        {
            if (command.Key is "W" or "A" or "S" or "D" or "SHIFT" or "SPACE")
            {
                if (command.Name == "keydown") movement.Add(command.Key);
                else if (command.Name == "keyup") movement.Remove(command.Key);
            }
            if (command.Name == "bgi-skill-wait" && movement.Count > 0)
                throw new NotSupportedException("等待战技冷却前须先释放由策略保持的移动键。");
        }
    }

    private static string? BgiLog(string message)
    {
        if (message.Length > 500 || message.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw new InvalidDataException("BGI 日志文本无效。");
        return message.Length == 0 ? null : message.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
    }

    private static SeatCommand[] BgiAfterCommands(string action, string parameters, string type)
    {
        if (type is not ("path" or "target")) throw new NotSupportedException($"BGI 动作 {action} 需要可到达的路线节点。");
        if (action == "use_gadget")
        {
            if (string.Equals(parameters, "not_wait", StringComparison.OrdinalIgnoreCase))
                return [new("keypress", "Z"), new("keypress", "Z"), new("wait", A: 300)];
            double seconds = 100;
            if (parameters.Length > 0 && (!double.TryParse(parameters, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out seconds) || !double.IsFinite(seconds) || seconds is < 0 or > 100))
                throw new InvalidDataException("小道具等待上限应为 0 至 100 秒。");
            return [new("keypress","Z"), new("bgi-gadget",A:(int)(seconds*1000)), new("wait",A:300)];
        }
        int turns = 1;
        if (parameters.Length > 0 && (!int.TryParse(parameters, NumberStyles.None, CultureInfo.InvariantCulture, out turns) || turns is < 1 or > 6))
            throw new NotSupportedException("绕圈拾取支持 1 到 6 圈。");
        return [new("bgi-pick-around", A: turns)];
    }

    private static SeatCommand? BgiScriptCommand(string command, string[] raw)
    {
        var args = raw.Select(value => value.ToLowerInvariant()).ToArray();
        static int DefaultDuration(string[] args, int fallback) => args.Length == 0 || Delay(args[0]) == 0 ? fallback : Delay(args[0]);
        static string? MouseButton(string value) => value switch
        {
            "left" or "lbutton" or "vk_lbutton" => "left",
            "right" or "rbutton" or "vk_rbutton" => "right",
            "middle" or "mbutton" or "vk_mbutton" => "middle",
            _ => null
        };
        if (command is "keydown" or "keyup" or "keypress" && args.Length == 1)
        {
            if (MouseButton(args[0]) is string button)
                return new SeatCommand(command == "keydown" ? "mousedown" : command == "keyup" ? "mouseup" : "click", button);
            if (command == "keypress" && args[0] is "escape" or "vk_escape" or "esc") return new("keypress", "ESCAPE");
        }
        return command switch
        {
            "e" or "skill" when args is ["wait"] or ["wait", "hold"] or ["hold", "wait"] =>
                new("bgi-skill-wait", "E", args.Length == 2 ? 1000 : 0),
            "ready" when args.Length == 0 => new("bgi-ready"),
            "e" or "skill" when args is ["fast"] or ["fast","hold"] or ["hold","fast"] =>
                new("bgi-fast","E",args.Length==2 ? 1000 : 0),
            "skill" when args.Length == 0 => new("keypress", "E"),
            "skill" when args is ["hold"] => new("hold", "E", 1000),
            "attack" when args.Length <= 1 => new("bgi-attack", A: args.Length == 0 ? 0 : Delay(args[0])),
            "charge" when args.Length <= 1 => new("bgi-charge", "left", DefaultDuration(args, 1000)),
            "dash" when args.Length <= 1 => new("mousehold", "right", DefaultDuration(args, 200)),
            "jump" when args.Length == 0 => new("keypress", "SPACE"),
            "walk" when args.Length == 2 && args[0] is "w" or "a" or "s" or "d" =>
                new("hold", args[0].ToUpperInvariant(), Delay(args[1])),
            "click" or "mousedown" or "mouseup" when args.Length == 0 => new(command, "left"),
            "click" or "mousedown" or "mouseup" when args.Length == 1 && MouseButton(args[0]) is string button => new(command, button),
            "scroll" when args.Length == 1 && int.TryParse(args[0], NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out int steps) && steps is >= -20 and <= 20 => new("wheel", A: steps * 120),
            _ => null
        };
    }

    [GeneratedRegex(@"(?:\bcharge|重击)\s*(?:\(|,|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BgiChargePattern();

    [GeneratedRegex(@"\b(?:e|skill)\s*\(\s*(?:hold\s*,\s*)?wait\s*(?:,\s*hold\s*)?\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BgiWaitSkillPattern();

    [GeneratedRegex(@"\bkey(?:press|down|up)\s*\(\s*(?:vk_)?[1-4]\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BgiSwitchPattern();
}
