using SoulLink.Services;

namespace SoulLink.Plugins.QqBot;

internal sealed partial class BotSession
{
    private async Task HandleGroupToolsAsync(BotConfig config, QqGroupSender sender, string command, string arg,
        MessagingTarget? selected, QqTransport api, QqDestination destination, string messageId, CancellationToken ct,
        Func<bool> canManage, Func<string, Task> reply,
        Func<string, QqTransport.ChoiceButton[][], Func<bool>, string, Task> card)
    {
        if (!canManage())
        {
            await reply("截图和快捷动作需要 SoulLink 的群管理员权限。");
            return;
        }

        bool screenshot = command is "截图" or "截图到本群";
        MessagingTarget[] Eligible() => (screenshot ? ScreenshotTargets() : ModuleMessaging.Targets())
            .Where(target => config.AllowsTarget(target.Id, target.User)).ToArray();
        bool TargetAllowed(MessagingTarget target) => canManage() && CurrentChoice(Eligible(), target) != null;
        var targets = Eligible();
        var target = CurrentChoice(targets, selected) ?? (selected == null && targets is [var only] ? only : null);
        if (target == null)
        {
            await reply(targets.Length == 0 ? "管理范围内没有可用会话。" : "请先发送「选会话」，再打开此功能。");
            return;
        }
        if (screenshot)
        {
            if (command == "截图")
            {
                await card($"要把「{target.Name}」的截图发到本群吗？", [[new("截图到本群", "截图到本群", SendCommand: true)]],
                    () => TargetAllowed(target), "截图会发到本群。如需继续，请 @机器人 发送「截图到本群」。");
                return;
            }
            try
            {
                bool Allowed() => TargetAllowed(target);
                var jpeg = await ModuleMessaging.CaptureAsync(target.Id, Allowed, ct).ConfigureAwait(false);
                if (Allowed()) await api.SendImageAsync(destination, jpeg, messageId, ct, Allowed).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                string failure = QqTransport.ScreenshotFailure(error);
                LogBus.Warn("QQ 群截图未送达", failure);
                await reply(failure);
            }
            return;
        }

        bool CanRunOn(string id) => canManage() && ModuleMessaging.Targets().Any(item =>
            item.Id == id && config.AllowsTarget(item.Id, item.User));
        MessagingAction[] Actions() => ModuleMessaging.Actions().Where(action =>
            action.Targets.Contains(target.Id) && action.Targets.All(CanRunOn)).ToArray();

        int pageIndex = 0;
        if (command is "群动作按钮" or "群动作翻页" or "群动作")
        {
            if (!_groupActionPages.TryGetValue(sender, out var offer) || !ReferenceEquals(offer.Config, config) ||
                offer.Expires <= _clock() || !SameSelectedTarget(offer.Target, target))
            {
                await reply("快捷动作卡片已失效，请重新打开「快捷动作」。");
                return;
            }
            if (command == "群动作翻页" && (arg == offer.Nonce || arg.Length == 0)) pageIndex = offer.Page + 1;
            else
            {
                int index;
                bool valid = command == "群动作按钮" ? TryInlinePicker(arg, offer.Nonce, out index, ActionPageSize)
                    : TryChoiceNumber(arg, out index) && command == "群动作";
                var requested = valid && index > 0 ? offer.Items.ElementAtOrDefault(index - 1) : null;
                if (requested != null && Actions().Where(action => action.Id == requested.Id && action.Name == requested.Name
                    && action.Targets.SequenceEqual(requested.Targets)).Take(2).ToArray() is [var actual]
                    && _groupActionPages.TryRemove(new(sender, offer)))
                {
                    await reply(await ModuleMessaging.RunAsync(actual.Id, CanRunOn, ct).ConfigureAwait(false));
                }
                else await reply("快捷动作已变更或按钮已失效，请重新打开列表。");
                return;
            }
        }

        var actions = Actions();
        if (actions.Length == 0) { await reply("此会话没有可执行的快捷动作。"); return; }
        foreach (var entry in _groupActionPages)
            if (entry.Value.Expires <= _clock()) _groupActionPages.TryRemove(entry);
        int pages = (actions.Length + ActionPageSize - 1) / ActionPageSize;
        pageIndex %= pages;
        var visible = actions.Skip(pageIndex * ActionPageSize).Take(ActionPageSize).ToArray();
        var page = new ActionPage(config, target, visible, pageIndex, ChoiceNonce(), _clock() + 120_000, false);
        var labels = visible.Select((action, index) => $"{index + 1}. {Compact(action.Name, 22)}").ToArray();
        var rows = labels.Select((label, index) => new QqTransport.ChoiceButton(label,
            $"群动作按钮 {page.Nonce}.{index + 1}", SendCommand: true)).Chunk(2).ToList();
        if (pages > 1) rows.Add([new("下一页", "群动作翻页 " + page.Nonce, SendCommand: true)]);
        string title = $"快捷动作 · {target.Name}" + (pages > 1 ? $"（{pageIndex + 1}/{pages}）" : "");
        string fallback = title + "\n" + string.Join("\n", labels) + "\n@机器人 发送「群动作 1」可以执行第 1 项。";
        if (pages > 1) fallback += "\n@机器人 发送「群动作翻页」可以翻页。";
        await card(title, rows.ToArray(), () => TargetAllowed(target) && visible.All(action => action.Targets.All(CanRunOn)),
            fallback.TruncateForQq());
        if (canManage()) _groupActionPages[sender] = page;
    }
}
