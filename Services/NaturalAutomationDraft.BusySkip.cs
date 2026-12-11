using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace SoulLink.Services;

internal static partial class NaturalAutomationDraft
{
    private static readonly Regex BusySkipForm = R(
        @"\A(?<initial>[^，,；;。!?！？]+?)\s*[，,]\s*(?:(?:如果|要是|若)\s*)?(?:BGI\s*)?"
        + @"(?:忙着|正忙|在忙|忙碌|忙)(?:(?:时|的时候)\s*)?(?:就\s*)?跳过(?:这次|本次)?\s*[，,；;]\s*"
        + @"(?<retry>[^，,；;。!?！？]+?)\s*(?:再试|重试)(?:一次)?(?:[，,]\s*(?:先别启用|暂不启用))?\z");
    private static readonly Regex DailyPrefix = R(@"\A(?:请\s*)?(?:" + ScopeToken + @"\s*)?(?:每天|每日)");

    internal sealed record BusySkipRequest(string InitialPrompt, TimeOnly RetryAt, bool RetryPeriodUnspecified);
    internal sealed record BusySkipReview(Plan Initial, TimeOnly RetryAt)
    {
        internal string Preview => $"{Initial.Accounts[0].User} · {KindName(Initial.BgiTask)}「{Initial.Groups[0]}」\n"
            + $"每日 {FormatClock(Initial.Times[0])} 检查状态，忙碌或未知则跳过这次。\n"
            + $"每日 {FormatClock(RetryAt)} 独立检查；若当天已经提交或上次提交结果待确认，则不重复提交。\n"
            + "待确认：需要 BetterGI 在提交任务的同一次操作中确认会话仍空闲，并返回可核对的结果。当前只能审阅。";
    }

    internal static ParseDisposition ParseBusySkip(string text, out BusySkipRequest? request, out string error)
    {
        request = null;
        error = "";
        if (text.Length > MaxText || text.Any(char.IsControl)) return ParseDisposition.NoMatch;
        try
        {
            var form = BusySkipForm.Match(NormalizePrompt(text.Trim()));
            if (!form.Success) return ParseDisposition.NoMatch;
            var initial = form.Groups["initial"].Value.Trim();
            if (!DailyPrefix.IsMatch(initial))
            {
                error = "请说明这是每天尝试的时间安排。";
                return ParseDisposition.Rejected;
            }
            string retryText = form.Groups["retry"].Value.Trim();
            if (!ParseClock(retryText, out var retry, out var assumed, allowUnqualified: true))
            {
                error = "请明确写出重试时刻，例如「五点再试」或「17:30 再试」。";
                return ParseDisposition.Rejected;
            }
            request = new(initial, retry, assumed);
            return ParseDisposition.Parsed;
        }
        catch (RegexMatchTimeoutException)
        {
            error = "请将口语预览缩短到首次时刻、忙时跳过和一次重试。";
            return ParseDisposition.Rejected;
        }
    }

    internal static BusySkipReview? ReviewBusySkip(Plan initial, BusySkipRequest request, out string error)
    {
        error = "";
        if (initial.Date.HasValue || initial.When != null || initial.Accounts.Length != 1 ||
            initial.Times.Length != 1 || initial.Groups.Length != 1 || initial.Group == null)
        {
            error = "忙时跳过预览只支持一个账号的一项现有 BetterGI 任务和两个明确时刻。";
            return null;
        }
        var first = initial.Times[0];
        var retry = request.RetryAt;
        if (request.RetryPeriodUnspecified)
        {
            if (retry.Hour == 12)
            {
                error = "请用 00:00 或 12:00 的格式说明重试的十二点。";
                return null;
            }
            retry = new TimeOnly(retry.Hour % 12 + (first.Hour >= 12 ? 12 : 0), retry.Minute, retry.Second);
        }
        if (retry <= first)
        {
            error = "重试时刻必须晚于同一天的初次时刻，两个时刻不能重复。";
            return null;
        }
        return new(initial, retry);
    }
}
