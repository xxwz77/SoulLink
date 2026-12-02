using System.Text.RegularExpressions;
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
        Task<string> Run(QqCommandOwner actor, string command, string argument) =>
            commands.ExecuteAsync(actor, command, argument, targets, expected => targets.Contains(expected),
                (id, start, allowed, ct) =>
                {
                    if (!allowed()) throw new InvalidOperationException("权限实时复核失败");
                    operations.Add((id, start));
                    return Task.FromResult("已处理");
                }, CancellationToken.None);
        static string Code(string prompt) => Regex.Match(prompt, @"确认注销 (\d{6})").Groups[1].Value;
        static void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
            Console.WriteLine("OK " + label);
        }
        var list = await Run(alice, "启动RDP", "");
        Check(list.Contains("one") && list.Contains("two") && !list.Contains("不可操作") && operations.Count == 0,
            "菜单列出可操作目标，选择前没有副作用");
        await Run(alice, "启动RDP", "后台");
        await Run(alice, "启动RDP", QuickActionPlan.PrimaryId);
        Check(operations.Count == 0, "同名不猜测，主会话不可操作");
        await Run(alice, "启动RDP", "two");
        Check(operations.SequenceEqual([("two",true)]), "启动固定到所选账号 ID");
        string code = Code(await Run(alice, "注销RDP", "one"));
        Check(code.Length == 6 && commands.HasPending && operations.Count == 1, "注销要求确认");
        foreach (var stranger in new[] { bob, otherGroup, dm }) await Run(stranger, "确认注销", code);
        Check(operations.Count == 1 && commands.HasPending, "其他成员、群和私聊不能代为确认");
        await Run(alice, "确认注销", code);
        await Run(alice, "确认注销", code);
        Check(operations.SequenceEqual([("two",true),("one",false)]) && !commands.HasPending, "确认只生效一次");
        code = Code(await Run(dm, "注销RDP", "two"));
        clock += 60_000;
        await Run(dm, "确认注销", code);
        Check(operations.Count == 2 && !commands.HasPending, "过期确认无效");
        code = Code(await Run(dm, "注销RDP", "two"));
        targets[1] = targets[1] with { User = "changed" };
        await Run(dm, "确认注销", code);
        Check(operations.Count == 2, "账号 ID 仍在但 Windows 用户变更时撤销确认");
        code = Code(await Run(dm, "注销RDP", "two"));
        targets[1] = targets[1] with { RdpTargetStamp = "another-device" };
        await Run(dm, "确认注销", code);
        Check(operations.Count == 2, "同名账号改指向其他机器后旧确认无效");
        code = Code(await Run(dm, "注销RDP", "one"));
        targets = [];
        await Run(dm, "确认注销", code);
        Check(operations.Count == 2, "目标授权撤回时不执行");
        return 0;
    }
}
