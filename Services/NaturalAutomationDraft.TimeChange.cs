using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using SoulLink.Models;

namespace SoulLink.Services;

internal static partial class NaturalAutomationDraft
{
    private static readonly Regex TimeChangeRequest = R(
        @"\A(?:请\s*)?把\s*(?<before>[^，,；;。！？!?]+?)\s*(?:改到|改成|改为|调到|挪到)\s*(?<after>[^，,；;。！？!?]+)\z");
    private static readonly Regex TimeChangeEnglish = R(
        @"\A(?:please\s+)?(?:move|change)\s+(?<before>[^,;.!?]+?)\s+to\s+(?<after>[^,;.!?]+)\z");

    internal sealed record TimeReview(string FlowId, string NodeId, string Before, string After, string Description);

    internal static ParseDisposition ReviewTimeChange(string text, AutomationFlow? draft, DateTime now,
        out TimeReview? review, out string error)
    {
        review = null;
        error = "";
        if (text.Length > MaxText || text.Any(char.IsControl))
            return ParseDisposition.NoMatch;

        string prompt = NormalizePrompt(text.Trim());
        Match form;
        try
        {
            form = TimeChangeRequest.Match(prompt);
            if (!form.Success) form = TimeChangeEnglish.Match(prompt);
        }
        catch (RegexMatchTimeoutException)
        {
            error = "请只填写原时刻和目标时刻。";
            return ParseDisposition.Rejected;
        }
        if (!form.Success) return ParseDisposition.NoMatch;
        if (draft == null || draft.Enabled)
        {
            error = "请在刚打开、尚未保存的语句草稿中改时刻。";
            return ParseDisposition.Rejected;
        }
        if (!ParseClock(form.Groups["before"].Value, out var before, out bool beforeAmbiguous, allowUnqualified: true) ||
            !ParseClock(form.Groups["after"].Value, out var after, out bool afterAmbiguous, allowUnqualified: true))
        {
            error = "请写出两个有效时刻，例如「把五点改到五点半」或「把 17:00 改到 17:30」。";
            return ParseDisposition.Rejected;
        }

        var clocks = draft.Nodes.Where(node => node.Type == FlowNodeType.TrigSchedule)
            .Select(node => (Node: node, Clock: ReadStoredClock(node))).Where(item => item.Clock.HasValue).ToArray();
        var matches = clocks.Where(item => beforeAmbiguous
                ? item.Clock!.Value.Hour % 12 == before.Hour % 12 &&
                  item.Clock.Value.Minute == before.Minute && item.Clock.Value.Second == before.Second
                : item.Clock!.Value == before)
            .OrderBy(item => item.Clock).ToArray();
        if (matches.Length != 1)
        {
            var options = (matches.Length > 1 ? matches : clocks)
                .Take(6).Select(item => FormatClock(item.Clock!.Value) + " " + DescribeTimeNode(draft, item.Node));
            error = matches.Length > 1
                ? "有多个定时节点匹配。请用具体时刻区分；同一时刻的多个节点可在画布中直接修改。"
                : "当前草稿没有匹配的原定时节点。";
            if (clocks.Length > 0) error += "\n候选：" + string.Join("、", options);
            return ParseDisposition.Rejected;
        }

        var (node, oldClock) = matches[0];
        if (draft.Nodes.Count(candidate => candidate.Id == node.Id) != 1)
        {
            error = "无法唯一定位定时节点，请在画布中检查。";
            return ParseDisposition.Rejected;
        }
        if (afterAmbiguous)
        {
            if (after.Hour == 12)
            {
                error = "请用 00:00 或 12:00 的格式说明十二点是午夜还是中午。";
                return ParseDisposition.Rejected;
            }
            after = new TimeOnly(after.Hour % 12 + (oldClock!.Value.Hour >= 12 ? 12 : 0), after.Minute, after.Second);
        }
        if (oldClock == after)
        {
            error = "草稿已经使用这个时刻。";
            return ParseDisposition.Rejected;
        }
        string recurrence = PlcSchedule.Recurrence(node);
        string date = node.Get("startDate");
        if (recurrence == "once")
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                error = "草稿的日期无效，请先在编辑器中检查日期。";
                return ParseDisposition.Rejected;
            }
            var local = day.ToDateTime(after);
            if (local <= now || TimeZoneInfo.Local.IsInvalidTime(local) || TimeZoneInfo.Local.IsAmbiguousTime(local))
            {
                error = "改后的单次时刻必须在将来，且是一个明确的本地时刻。";
                return ParseDisposition.Rejected;
            }
        }
        else if (recurrence != "daily")
        {
            error = "此入口支持每日或单次时刻。其他重复周期请在画布中调整。";
            return ParseDisposition.Rejected;
        }
        if (clocks.Any(item => item.Node != node && item.Clock == after &&
            PlcSchedule.Recurrence(item.Node) == recurrence && (recurrence != "once" || item.Node.Get("startDate") == date)))
        {
            error = "目标时刻在草稿中已存在，请选另一个时刻。";
            return ParseDisposition.Rejected;
        }

        review = new(draft.Id, node.Id, FormatClock(oldClock!.Value), FormatClock(after), DescribeTimeNode(draft, node));
        return ParseDisposition.Parsed;
    }

    internal static bool ApplyTimeChange(string text, AutomationFlow draft, DateTime now, TimeReview reviewed)
    {
        if (ReviewTimeChange(text, draft, now, out var current, out _) != ParseDisposition.Parsed || current != reviewed)
            return false;
        draft.FindNode(reviewed.NodeId)!.Set("time", reviewed.After);
        return true;
    }

    private static TimeOnly? ReadStoredClock(FlowNode node) =>
        ParseClock(PlcSchedule.ClockText(node), out var time) ? time : null;

    private static string FormatClock(TimeOnly clock) => clock.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private static string DescribeTimeNode(AutomationFlow draft, FlowNode node)
    {
        var next = draft.Edges.Where(edge => edge.From == node.Id).Select(edge => draft.FindNode(edge.To))
            .FirstOrDefault(candidate => candidate != null);
        if (next == null) return node.Title;
        string action = next.Get("groups", next.Get("name", next.Title));
        string user = next.Get("user");
        return user.Length == 0 ? action : user + " · " + action;
    }
}
