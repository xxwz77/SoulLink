using System.Globalization;
using System.Security.Cryptography;
using SoulLink.Services;

namespace SoulLink.Plugins.QqBot;

internal sealed partial class BotSession
{
    private const int ChoicePageSize = 4;
    private const int ActionPageSize = 8;
    private enum ChoicePurpose { Select, Status, Screenshot, Restart, Actions }

    private static BotPermission ChoicePermission(ChoicePurpose purpose) => purpose switch
    {
        ChoicePurpose.Screenshot => BotPermission.Screenshot,
        ChoicePurpose.Restart => BotPermission.Rdp,
        ChoicePurpose.Actions => BotPermission.Actions,
        _ => BotPermission.None,
    };
    private sealed record PendingChoice(ChoicePurpose Purpose, MessagingTarget[] Eligible, int Page,
        string Nonce, long Expires, string Hint)
    {
        internal int Pages => (Eligible.Length + ChoicePageSize - 1) / ChoicePageSize;
        internal MessagingTarget[] Visible => Eligible.Skip(Page * ChoicePageSize).Take(ChoicePageSize).ToArray();
    }
    private sealed record PrivateSelection(BotConfig Config, MessagingTarget? Selected, PendingChoice? Pending);

    private static bool IsPickerCommand(string command) => command is "会话列表" or "选择第1项" or "选择第2项"
        or "下一页" or "会话下一页" or "确认选择" or "会话按钮" or "会话翻页";

    private static string ChoiceNonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(8));

    private static MessagingTarget? CurrentOffered(MessagingTarget[] targets, MessagingTarget? offered)
        => CurrentChoice(targets, offered) is { } current && offered?.Name == current.Name ? current : null;

    private async Task OfferPrivateTargetsAsync(BotConfig config, string openId, MessagingTarget[] targets, MessagingTarget? selected,
        Func<string, string, QqTransport.ChoiceButton[][], Func<bool>, Task> send, Func<MessagingTarget, BotPermission, bool> allowed,
        string hint, ChoicePurpose purpose, PendingChoice? page = null)
    {
        var pending = page ?? new(purpose, targets, 0, ChoiceNonce(), _clock() + 120_000, hint);
        var visible = pending.Visible;
        var lines = new List<string>();
        if (pending.Hint.Length != 0) lines.Add(pending.Hint);
        lines.Add(pending.Pages == 1 ? "请选择会话（2 分钟内有效）" : $"请选择会话（{pending.Page + 1}/{pending.Pages}，2 分钟内有效）");
        if (purpose == ChoicePurpose.Screenshot) lines.Add("选定后会直接回复截图。发「取消」可取消本次请求。");
        if (purpose == ChoicePurpose.Status) lines.Add("选定后会直接回复状态。发「取消」可取消本次请求。");
        string richText = string.Join("\n", lines);
        var rows = new List<QqTransport.ChoiceButton[]>();
        for (int index = 0; index < visible.Length; index++)
        {
            var target = visible[index];
            int number = index + 1;
            string name = string.IsNullOrWhiteSpace(target.Name) ? target.User : target.Name;
            bool duplicate = pending.Eligible.Count(item => string.Equals(item.Name, target.Name, StringComparison.OrdinalIgnoreCase)) > 1;
            string status = (target.Online ? " · 在线" : " · 离线") +
                (selected != null && SameSelectedTarget(target, selected) ? " · 已选" : "");
            string detail = duplicate ? $"（{Compact(target.User, 32)}）" : "";
            lines.Add($"{number}. {Compact(name, 40)}{detail}{status}");
            string label = Compact(name, duplicate ? 9 : 14) + (duplicate ? $"（{Compact(target.User, 6)}）" : "") + status;
            rows.Add([new(label, $"会话按钮 {pending.Nonce}.{number}", SendCommand: true)]);
        }
        // Distinct names or Windows users can produce the same shortened button label.
        foreach (var duplicate in rows.Select((row, index) => (Row: row, Number: index + 1))
            .GroupBy(item => item.Row[0].Label, StringComparer.Ordinal).Where(group => group.Count() > 1))
        {
            foreach (var (row, number) in duplicate) row[0] = row[0] with { Label = $"{number}. {row[0].Label}" };
        }
        if (pending.Pages > 1) rows.Add([new("下一页", "会话翻页 " + pending.Nonce, SendCommand: true)]);
        lines.Add(pending.Pages > 1 ? "回复编号，或发「下一页」。" : "回复编号即可选中。");
        BotPermission permission = ChoicePermission(purpose);
        await send(richText.TruncateForQq(), string.Join("\n", lines).TruncateForQq(), rows.ToArray(),
            () => pending.Expires > _clock() && visible.All(target => allowed(target, permission))).ConfigureAwait(false);
        if (ReferenceEquals(_config, config))
            _privateSelections[openId] = new(config, selected, pending);
    }

    private static string Compact(string value, int length)
    {
        var text = new StringInfo(new string(value.Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray()).Trim());
        return text.LengthInTextElements <= length ? text.String : text.SubstringByTextElements(0, length - 1) + "…";
    }

    private static bool TryInlinePicker(string argument, string nonce, out int number, int pageSize = ChoicePageSize)
    {
        number = 0;
        return argument.Length == nonce.Length + 2 && argument.StartsWith(nonce + ".", StringComparison.Ordinal)
            && TryChoiceNumber(argument[(nonce.Length + 1)..], out number) && number >= 1 && number <= pageSize;
    }

    private async Task HandleGroupSelectionAsync(BotConfig config, QqGroupSender sender, string command, string arg,
        MessagingTarget[] targets, Func<MessagingTarget, bool> allowed, Func<string, Task> reply,
        Func<string, QqTransport.ChoiceButton[][], string, Func<bool>, Task> sendChoices,
        Func<MessagingTarget, Task> replyAfterSelection, string? hint = null)
    {
        if (targets.Length == 0)
        {
            await reply("你在此群没有获准操作的会话。请通过「菜单」检查绑定与授权。");
            return;
        }
        _groupChoices.TryGetValue(sender, out var pending);
        if (pending == null || pending.Expires <= _clock()) pending = null;
        bool nextPage = command == "群会话翻页" && pending != null && (arg == pending.Nonce || arg.Length == 0);
        bool showText = arg == "文字";
        if (command == "群会话翻页" && !nextPage)
        {
            await reply("会话列表已失效，请重新打开「选会话」。");
            return;
        }
        if (nextPage || (command != "群会话按钮" && (arg.Length == 0 || showText)))
        {
            foreach (var entry in _groupChoices)
                if (entry.Value.Expires <= _clock()) _groupChoices.TryRemove(entry);
            int pages = (targets.Length + ChoicePageSize - 1) / ChoicePageSize;
            int page = nextPage ? (pending!.Page + 1) % pages : 0;
            var offer = new PendingChoice(ChoicePurpose.Select, targets, page, ChoiceNonce(), _clock() + 120_000, "");
            var visible = offer.Visible;
            _groupSelections.TryGetValue(sender, out var selected);
            var labels = visible.Select(target => Compact(target.Name, 22) + (target.Online ? " · 在线" : " · 离线") +
                (selected != null && SameSelectedTarget(target, selected) ? " · 已选" : "")).ToArray();
            var rows = labels.Select((label, index) => new QqTransport.ChoiceButton[]
                { new($"{index + 1}. {label}", $"群会话按钮 {offer.Nonce}.{index + 1}", SendCommand: true) }).ToList();
            string title = (hint == null ? "" : hint + "\n") + (pages == 1 ? "请选择 RDP 会话" : $"请选择 RDP 会话（{page + 1}/{pages}）");
            string fallback = title + "\n" + string.Join("\n", labels.Select((label, index) => $"{index + 1}. {label}")) +
                "\n请 @机器人 发送「选会话 1」来选择第 1 项。";
            if (pages > 1)
            {
                rows.Add([new("下一页", "群会话翻页 " + offer.Nonce, SendCommand: true)]);
                fallback += "\n发送「群会话翻页」可查看下一页。";
            }
            if (showText || nextPage && arg.Length == 0) await reply(fallback.TruncateForQq());
            else await sendChoices(title, rows.ToArray(), fallback.TruncateForQq(), () => visible.All(allowed));
            if (ReferenceEquals(_config, config)) _groupChoices[sender] = offer;
            return;
        }
        MessagingTarget? chosen;
        if (command == "群会话按钮")
            chosen = pending != null && TryInlinePicker(arg, pending.Nonce, out int index)
                ? CurrentOffered(targets, pending.Visible.ElementAtOrDefault(index - 1)) : null;
        else if (TryChoiceNumber(arg, out int number))
            chosen = pending != null && number > 0 ? CurrentOffered(targets, pending.Visible.ElementAtOrDefault(number - 1)) : null;
        else chosen = Resolve(targets, arg);
        if (chosen == null || !allowed(chosen))
        {
            await reply("会话不可用或已变化，请重新打开「选会话」。");
            return;
        }
        _groupChoices.TryRemove(sender, out _);
        _groupActionPages.TryRemove(sender, out _);
        _rdp.Cancel(new(sender.GroupOpenId, sender.MemberOpenId));
        _groupSelections[sender] = chosen;
        await replyAfterSelection(chosen);
    }

}
