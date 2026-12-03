using System.Collections.Concurrent;
using System.Globalization;
using SoulLink.Services;

namespace SoulLink.Plugins.QqBot;

internal sealed partial class BotSession
{
    private sealed record OverviewOffer(MessagingTarget Target, string Nonce, long Expires);
    private readonly ConcurrentDictionary<QqCommandOwner, OverviewOffer> _overviewOffers = new();

    private async Task ReplyOverviewAsync(QqCommandOwner owner, string command, string argument, MessagingTarget[] targets,
        MessagingTarget? selected, QqTransport api, QqDestination destination, string messageId, CancellationToken ct,
        Func<MessagingTarget, bool> allowed, Func<string, Task> reply, Func<Task> choose, bool interaction = false)
    {
        bool groups = command == "配置组状态";
        int page = 1;
        _overviewOffers.TryGetValue(owner, out var offer);
        MessagingTarget? target;
        if (command == "运行卡片")
        {
            if (offer == null || offer.Expires <= _clock() || !argument.StartsWith(offer.Nonce + ".", StringComparison.Ordinal)
                || !TryChoiceNumber(argument[(offer.Nonce.Length + 1)..], out int option) || option <= 0)
            {
                await reply("卡片按钮已失效，请打开最新的卡片或从菜单重新查询。");
                return;
            }
            groups = option > 1;
            page = groups ? option - 1 : 1;
            target = CurrentChoice(targets, offer.Target);
            command = groups ? "配置组状态" : "运行概况";
        }
        else if (groups && argument.StartsWith('第') && argument.EndsWith('页') &&
            int.TryParse(argument.AsSpan(1, argument.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out int requestedPage))
        {
            if (requestedPage <= 0) { await reply("请填写有效的页码。"); return; }
            page = requestedPage;
            target = offer != null && offer.Expires > _clock() ? CurrentChoice(targets, offer.Target) : selected;
        }
        else target = argument.Length == 0 ? selected : Resolve(targets, argument);
        if (target == null || !allowed(target))
        {
            if (argument.Length == 0 && targets.Length > 0) await choose();
            else await reply("没找到该会话，或你没有查看权限。");
            return;
        }
        bool Authorized() => allowed(target) && !ct.IsCancellationRequested;
        try
        {
            var data = await ModuleMessaging.ReadOverviewAsync(target, !groups, Authorized, ct).ConfigureAwait(false);
            if (data == null)
            {
                if (Authorized()) await reply("该会话暂时没有可读取的总览数据。");
                return;
            }
            int pages = Math.Max(1, (data.Groups.Length + QqOverviewCard.GroupsPerPage - 1) / QqOverviewCard.GroupsPerPage);
            if (page > pages) { await reply($"配置组状态共 {pages} 页。"); return; }
            byte[] jpeg = await QqOverviewCard.RenderAsync(data, groups, page, ct).ConfigureAwait(false);
            if (!Authorized()) return;
            await api.SendImageAsync(destination, jpeg, messageId, ct, Authorized, msgSeq: 1, interaction: interaction).ConfigureAwait(false);
            if (!Authorized()) return;

            foreach (var expired in _overviewOffers)
                if (expired.Value.Expires <= _clock()) _overviewOffers.TryRemove(expired);
            var current = new OverviewOffer(target, ChoiceNonce(), _clock() + 120_000);
            _overviewOffers[owner] = current;
            QqTransport.ChoiceButton Button(string label, int option) =>
                new(label, $"运行卡片 {current.Nonce}.{option}", SendCommand: true);
            var navigation = new List<QqTransport.ChoiceButton>(2);
            if (groups && page > 1) navigation.Add(Button("上一页", page));
            if (groups && page < pages) navigation.Add(Button("下一页", page + 2));
            var rows = new List<QqTransport.ChoiceButton[]>();
            if (navigation.Count > 0) rows.Add(navigation.ToArray());
            rows.Add([groups ? Button("运行概况", 1) : Button("配置组状态", 2), new("返回菜单", "菜单", SendCommand: true)]);
            string heading = groups && pages > 1 ? $"{target.Name} · 配置组状态（{page}/{pages}）" : $"{target.Name} · {command}";
            string fallback = navigation.Count == 0 ? heading :
                $"{heading}\n可发送「配置组状态 第{(page < pages ? page + 1 : page - 1)}页」。";
            await api.SendChoicesAsync(destination, heading, messageId, rows.ToArray(), ct, Authorized, 2, fallback, interaction)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (Authorized())
        {
            LogBus.Warn($"QQ {command}图片未送达", error.GetType().Name);
            await reply($"{command}暂时无法生成或发送，请稍后重试。");
        }
    }
}
