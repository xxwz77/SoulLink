using SoulLink.Plugins.QqBot;
using SoulLink.Services;

internal static class QqRdpCommandCheck
{
    internal static async Task<int> RunAsync()
    {
        long clock = 0;
        var commands = new QqRdpCommands(() => clock);
        var alice = new QqCommandOwner("group-one", "alice");
        var bob = alice with { MemberId = "bob" };
        var otherGroup = alice with { GroupId = "group-two" };
        var dm = alice with { GroupId = null };
        MessagingTarget[] targets = [
            new("one","后台","u1",false), new("two","后台","u2",true),
            new(QuickActionPlan.PrimaryId,"不可操作的主用户","console",true)];
        var operations = new List<(string Id, bool Start)>();
        int loginGeneration = 0;
        string Identity(string id) => $"{id}/{loginGeneration}";
        async Task<QqRdpCommands.Reply> Run(QqCommandOwner actor, string command, string argument, bool deliver = true)
        {
            var reply = await commands.ExecuteAsync(actor, command, argument, targets, expected => targets.Contains(expected),
                Identity, (id, start, allowed, ct, expectedStamp) =>
                {
                    if (!allowed()) throw new InvalidOperationException("权限实时复核失败");
                    if (!start && expectedStamp != Identity(id)) return Task.FromResult((false, "登录实例已改变"));
                    operations.Add((id, start));
                    return Task.FromResult((true, "已处理"));
                }, CancellationToken.None);
            if (deliver) reply.PromptDelivered?.Invoke();
            return reply;
        }
        static void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
            Console.WriteLine("OK " + label);
        }
        var list = await Run(alice, "启动RDP", "");
        Check(list.Text.Contains("one") && list.Text.Contains("two") && !list.Text.Contains("不可操作") && operations.Count == 0,
            "菜单列出可操作目标，选择前没有副作用");
        await Run(alice, "启动RDP", "后台");
        await Run(alice, "启动RDP", QuickActionPlan.PrimaryId);
        Check(operations.Count == 0, "同名不猜测，主会话不可操作");
        var start = await Run(alice, "启动RDP", "two");
        Check(start.StartupCompleted && start.Target?.Id == "two" && operations.SequenceEqual([("two",true)]), "启动固定到所选账号 ID");
        await Run(alice, "注销RDP", "one", deliver: false);
        Check(!commands.HasPending, "发送失败的注销提示不能被盲目确认");
        var prompt = await Run(alice, "注销RDP", "one");
        Check(prompt.Text.Contains("「确认注销」") && !prompt.Text.Contains("one") && commands.HasPending && operations.Count == 1,
            "注销要求纯文字确认且不暴露账号 ID");
        foreach (var stranger in new[] { bob, otherGroup, dm }) await Run(stranger, "确认注销", "");
        await Run(alice, "确认注销", "123456");
        Check(operations.Count == 1 && commands.HasPending, "其他成员、群、私聊和无对应挑战的旧数字码均不能确认");
        await Run(alice, "确认注销", "");
        await Run(alice, "确认注销", "");
        Check(operations.SequenceEqual([("two",true),("one",false)]) && !commands.HasPending, "确认只生效一次");
        await Run(dm, "注销RDP", "two");
        clock += 60_000;
        var timeout = await Run(dm, "确认注销", "");
        Check(timeout.Text.Contains("超时") && operations.Count == 2 && !commands.HasPending, "过期确认无效");
        await Run(dm, "注销RDP", "two");
        loginGeneration++;
        var changedLogin = await Run(dm, "确认注销", "");
        Check(changedLogin.Text == "登录实例已改变" && operations.Count == 2, "同一 Windows 用户重新登录后旧确认无效");
        await Run(dm, "注销RDP", "two");
        targets[1] = targets[1] with { User = "changed" };
        await Run(dm, "确认注销", "");
        Check(operations.Count == 2, "账号 ID 仍在但 Windows 用户变更时撤销确认");
        await Run(dm, "注销RDP", "two");
        targets[1] = targets[1] with { RdpTargetStamp = "another-device" };
        await Run(dm, "确认注销", "");
        Check(operations.Count == 2, "同名账号改指向其他机器后旧确认无效");
        await Run(dm, "注销RDP", "one");
        targets = [];
        await Run(dm, "确认注销", "");
        Check(operations.Count == 2, "目标授权撤回时不执行");
        return 0;
    }
}
