using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using SoulLink.Plugins.QqBot;
using SoulLink.Services;

const string app = "11111111";
const string secret = "qq-session-fixture";
const string group = "verified-group";
const string member = "first-member";
const string peer = "another-member";
const string personal = "private-openid";
const string otherGroup = "second-verified-group";
const string unboundGroup = "group-without-binding";
using var reservation = new TcpListener(IPAddress.Loopback, 0);
reservation.Start();
int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
reservation.Stop();
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
var token = deadline.Token;
using var fallback = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
using var inbound = new HttpClient(fallback, disposeHandler: false) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
using var apiFixture = new QqApiFixture(app);
using var outbound = new HttpClient(apiFixture, disposeHandler: false);
var configuration = new BotConfig(app, secret, port, [], WebhookEnabled: false, Notifications:
[
    new(new(QqDestinationKind.Group, group), ""),
    new(new(QqDestinationKind.Group, otherGroup), ""),
], GroupCommandsEnabled: true, GroupRdpGrants:
[
    new(group, member, "session-a", "user-a"),
    new(group, member, "session-b", "user-b"),
    new(group, member, QuickActionPlan.PrimaryId, "master-user"),
    new(group, peer, "session-a", "user-a"),
    new(otherGroup, member, "session-a", "user-a"),
    new(unboundGroup, member, "session-a", "user-a"),
]);
long choiceClock = 0;
var session = new BotSession(configuration, token, outbound, () => { }, () => Interlocked.Read(ref choiceClock));
session.Start();
try
{
    Require(session.Started, "Start the test bot loopback callback.");
    await Command("group-menu-card", group, member, "菜单");
    Require(apiFixture.Replies.Single(reply => reply.MessageId == "group-menu-card") is
        { IsGroup: true, AutoSendButtons: true, Buttons: ["选会话", "当前会话", "RDP", "我的ID"] } &&
        ModuleMessaging.Calls.IsEmpty, "The group menu sends a clickable control card without executing an operation.");
    session.Update(configuration with { GroupManagers = [new(group, member)] });
    await Command("group-tools-menu-card", group, member, "菜单");
    Require(apiFixture.Replies.Single(reply => reply.MessageId == "group-tools-menu-card") is
        { IsGroup: true, AutoSendButtons: true, Buttons: ["选会话", "当前会话", "截图到本群", "快捷动作", "配置组状态", "运行概况", "RDP", "我的ID"] } &&
        ModuleMessaging.Calls.IsEmpty && ModuleMessaging.Captures.IsEmpty, "The manager's card adds the tools without running them.");
    await Command("group-selection-card", group, member, "选会话 甲会话");
    Require(apiFixture.Replies.Single(reply => reply.MessageId == "group-selection-card") is
        { IsGroup: true, AutoSendButtons: true, Content: "已选择 甲会话 · 在线。",
          Buttons: ["选会话", "当前会话", "截图到本群", "快捷动作", "配置组状态", "运行概况", "RDP", "我的ID"] } &&
        ModuleMessaging.Calls.IsEmpty && ModuleMessaging.Captures.IsEmpty,
        "Choosing a group session immediately opens its function card without running an operation.");
    await Command("group-overview-picture", group, member, "运行概况");
    Require(apiFixture.Replies.Any(reply => reply is { MessageId: "group-overview-picture", IsGroup: true, MessageType: 7 }) &&
        ModuleMessaging.OverviewRequests.ToArray().SequenceEqual([("session-a", true)]), "The group overview reads and sends only the selected session.");
    await Command("group-overview-denied", group, peer, "配置组状态 甲会话");
    Require(ModuleMessaging.OverviewRequests.Count == 1, "A group member with legacy RDP permission cannot publish overview data.");
    await Command("group-groups-page-one", group, member, "配置组状态 乙会话");
    await WaitFor(() => apiFixture.Replies.Any(reply => reply is { MessageId: "group-groups-page-one", Sequence: 2 }));
    var firstPage = apiFixture.Replies.Single(reply => reply is { MessageId: "group-groups-page-one", Sequence: 2 });
    Require(firstPage is { AutoSendButtons: true, Labels: ["下一页", "运行概况", "返回菜单"] },
        "The first group page provides clickable navigation and report switching.");
    await Command("group-groups-page-two", group, member, firstPage.Buttons![0]);
    await WaitFor(() => apiFixture.Replies.Any(reply => reply is { MessageId: "group-groups-page-two", Sequence: 2 }));
    var secondPage = apiFixture.Replies.Single(reply => reply is { MessageId: "group-groups-page-two", Sequence: 2 });
    Require(secondPage is { AutoSendButtons: true, Labels: ["上一页", "运行概况", "返回菜单"] } &&
        ModuleMessaging.OverviewRequests.TakeLast(2).SequenceEqual([("session-b", false), ("session-b", false)]),
        "Paging retains the explicitly requested session independently of the saved selection.");
    Require((await Command("group-groups-expired", group, member, firstPage.Buttons[0])).Contains("已失效"),
        "A previous navigation card is rejected after it has been replaced.");
    ModuleMessaging.OverviewRequests.Clear();
    session.Update(configuration);
    string pick = await Command("menu-start", group, member, "启动RDP");
    Require(pick.Contains("甲会话 · 在线", StringComparison.Ordinal) &&
        pick.Contains("乙会话 · 离线", StringComparison.Ordinal) &&
        !pick.Contains("session-a", StringComparison.Ordinal) &&
        !pick.Contains("未授权会话", StringComparison.Ordinal) && !pick.Contains("主会话", StringComparison.Ordinal)
        && ModuleMessaging.Calls.IsEmpty, "A menu command without arguments lists only authorized non-primary sessions.");

    Require((await Command("group-select-number", group, member, "选会话 2")).Contains("已选择 乙会话") &&
        await Command("group-selected-status", group, member, "当前会话") == "乙会话 · 离线" &&
        !(await Command("group-peer-status", group, peer, "当前会话")).Contains("乙会话") &&
        (await Command("group-switch-by-name", group, member, "选会话 甲会话")).Contains("已选择 甲会话") &&
        ModuleMessaging.Calls.IsEmpty, "Group selection is scoped to the member and does not start a session.");
    string start = await Command("choose-start", group, member, "启动 rdp");
    Require(start.Contains("已记录启动 session-a") && start.Contains("私聊发送「截图」") && ModuleMessaging.Captures.IsEmpty &&
        ModuleMessaging.Calls.ToArray().SequenceEqual([("session-a", true)]),
        "The next @ command chooses the named session and calls only the fake start delegate.");
    string denied = await Command("wrong-target", group, member, "启动RDP session-c");
    Require(denied.Contains("已授权", StringComparison.Ordinal) && ModuleMessaging.Calls.Count == 1,
        "A direct target argument cannot bypass member grants.");

    string prompt = await Command("choose-logoff", group, member, "注销RDP");
    Require(prompt.Contains("「确认注销」") && prompt.Contains("甲会话", StringComparison.Ordinal) && !prompt.Contains("session-a") &&
        ModuleMessaging.Calls.Count == 1, "Selecting a session returns a plain-text prompt without account ID and no logoff before confirmation.");
    const string confirm = "确认注销";

    Require((await Command("from-peer", group, peer, confirm)).Contains("没有等待确认", StringComparison.Ordinal)
        && (await Command("from-other-group", otherGroup, member, confirm)).Contains("没有等待确认", StringComparison.Ordinal)
        && (await Command("extra-confirm-code", group, member, "确认注销 123456")).Contains("直接发送")
        && ModuleMessaging.Calls.Count == 1, "Another sender, another conversation and an obsolete code cannot perform the operation.");
    Require(await Command("from-origin", group, member, confirm) == "已记录注销 session-a"
        && ModuleMessaging.Calls.ToArray().SequenceEqual([("session-a", true), ("session-a", false)]),
        "The original group/member confirms the selected target exactly once.");

    await Post("from-origin", group, member, confirm);
    Require((await Command("new-message-replay", group, member, confirm)).Contains("没有等待确认", StringComparison.Ordinal)
        && apiFixture.Replies.Count(item => item.MessageId == "from-origin") == 1 && ModuleMessaging.Calls.Count == 2,
        "Both repeated callback delivery and the same command in a fresh message leave one logoff.");

    await Post("unbound", unboundGroup, member, "启动RDP session-a");
    Require((await Command("still-bound", group, member, "我的ID")).Contains(member, StringComparison.Ordinal)
        && apiFixture.Replies.All(item => item.MessageId != "unbound") && ModuleMessaging.Calls.Count == 2,
        "A signed @ event for an unbound group cannot enter BotSession or call the target delegate.");
    const string newMember = "member-without-rdp-grants";
    Require((await Command("lowercase-id", group, newMember, "我的id")).Contains(newMember, StringComparison.Ordinal)
        && (await Command("spaced-id", group, newMember, "我的 Id")).Contains(newMember, StringComparison.Ordinal)
        && (await Command("group-alias", group, newMember, "／获取 ID")).Contains(newMember, StringComparison.Ordinal)
        && ModuleMessaging.Calls.Count == 2,
        "The group ID lookup accepts mixed case and returns an ID before the member has any RDP grants.");

    const string fullGroup = "GROUP_MESSAGE_CREATE";
    var self = new[] { new { member_openid = "fixture-bot", is_you = true, scope = "single" } };
    var otherMention = new[] { new { member_openid = "other-bot", is_you = false, scope = "single" } };
    var all = new[] { new { member_openid = "all", is_you = true, scope = "all" } };
    var noGroupBindings = configuration with { Notifications = [], WebhookEnabled = true };
    session.Update(noGroupBindings);
    var savedGroupGrants = session.Config.GroupGrants.ToArray();
    int repliesBeforeUnboundIdentity = apiFixture.Replies.Count;
    await Post("unbound-at-id", unboundGroup, newMember, "我的ID");
    await Post("unbound-full-id", unboundGroup, peer, "<@fixture-bot> 我的ID", fullGroup, self);
    await Command("drain-unbound-id", null, personal, "我的ID");
    RequireIdentityReply("unbound-at-id", unboundGroup, newMember);
    RequireIdentityReply("unbound-full-id", unboundGroup, peer);

    await Post("unbound-at-id", unboundGroup, newMember, "<@fixture-bot> 我的ID", fullGroup, self);
    await Post("unbound-full-id", unboundGroup, peer, "我的ID");
    await Command("drain-unbound-dual-delivery", null, personal, "我的ID");
    Require(apiFixture.Replies.Count == repliesBeforeUnboundIdentity + 4,
        "Dual delivery in either order adds no reply beyond the two identity replies and two queue markers.");
    Require(ReferenceEquals(session.Config, noGroupBindings) && session.Config.Bindings.Length == 0 &&
        session.Config.GroupGrants.SequenceEqual(savedGroupGrants) && session.Config.Grants.Length == 0 &&
        ModuleMessaging.Calls.Count == 2, "Unbound identity lookup neither binds the group nor grants or runs an operation.");

    await Post("legacy-directed-id", unboundGroup, peer, "<@fixture-bot> 我的ID", mentions: new[] { new { id = "fixture-bot" } });
    await Command("drain-legacy-directed", null, personal, "我的ID");
    RequireIdentityReply("legacy-directed-id", unboundGroup, peer);
    int repliesBeforeUnboundDenials = apiFixture.Replies.Count;
    await Post("at-everyone-metadata", unboundGroup, peer, "我的ID", mentions: new[] { new { id = "all" } });
    await Post("unbound-at-other-mention", unboundGroup, newMember, "<@other-bot> 我的ID", mentions: otherMention);
    await Post("unbound-at-all", unboundGroup, newMember, "<@all> 我的ID", mentions: all);
    await Post("unbound-at-all-tag", unboundGroup, newMember, "<@all> 我的ID");
    await Post("unbound-full-other-mention", unboundGroup, newMember, "<@other-bot> 我的ID", fullGroup, otherMention);
    await Post("unbound-full-all", unboundGroup, newMember, "<@all> 我的ID", fullGroup, all);
    await Post("unbound-full-unaddressed", unboundGroup, newMember, "我的ID", fullGroup);
    await Post("unbound-chat", unboundGroup, newMember, "请问在哪里看我的ID？", fullGroup);
    await Post("unbound-at-chat", unboundGroup, newMember, "请问在哪里看我的ID？");
    await Post("unbound-rdp-after-lookup", unboundGroup, member, "启动RDP session-a");
    await Command("drain-unbound-denials", null, personal, "我的ID");
    Require(apiFixture.Replies.Count == repliesBeforeUnboundDenials + 1 && ModuleMessaging.Calls.Count == 2,
        "The unbound route ignores wrong mentions, @all, unaddressed queries, chat and management commands even with a saved grant.");

    session.Update(configuration with { GroupCommandsEnabled = false, WebhookEnabled = true });
    int repliesBeforeDisabledGroup = apiFixture.Replies.Count;
    await Post("disabled-unbound-at-id", unboundGroup, newMember, "我的ID");
    await Post("disabled-unbound-full-id", unboundGroup, newMember, "<@fixture-bot> 我的ID", fullGroup, self);
    await Post("disabled-bound-at-id", group, newMember, "我的ID");
    await Command("drain-disabled-group", null, personal, "我的ID");
    Require(apiFixture.Replies.Count == repliesBeforeDisabledGroup + 1 && ModuleMessaging.Calls.Count == 2,
        "Closing group commands keeps all group identity routes silent.");
    session.Update(configuration);

    Require((await Command("full-legacy-tag", group, newMember, "<@fixture-bot> 我的ID", fullGroup, self)).Contains(newMember)
        && (await Command("full-new-tag", group, newMember, "<qqbot-at-user id=\"fixture-bot\" /> 我的ID", fullGroup, self)).Contains(newMember)
        && (await Command("full-plain-text", group, newMember, "我的ID", fullGroup, self)).Contains(newMember),
        "Only a Tencent-signed self mention in full group mode routes both tag forms and plain identity text.");
    await Post("full-other-mention", group, newMember, "<@other-bot> 我的ID", fullGroup, otherMention);
    await Post("full-contradiction", group, newMember, "<@other-bot> 我的ID", fullGroup, self);
    await Post("full-ambiguous", group, newMember, "我的ID", fullGroup, self.Concat(otherMention).ToArray());
    await Post("full-unaddressed", group, newMember, "我的ID", fullGroup);
    await Post("full-all", group, newMember, "<@all> 我的ID", fullGroup, all);
    await Post("full-all-plain", group, newMember, "我的ID", fullGroup, all);
    await Post("full-rdp", group, member, "<@fixture-bot> 启动RDP session-a", fullGroup, self);
    await Post("full-legacy-tag", group, newMember, "我的ID");
    await Post("lookup-rejected", group, newMember, "我的ID");
    await Command("drain-identity-tests", group, newMember, "我的ID");
    Require(apiFixture.Replies.All(item => item.MessageId is not ("full-other-mention" or "full-contradiction" or "full-ambiguous"
        or "full-unaddressed" or "full-all" or "full-all-plain" or "full-rdp")) &&
        apiFixture.Replies.Count(item => item.MessageId == "full-legacy-tag") == 1 && ModuleMessaging.Calls.Count == 2,
        "Unsupported and ambiguous full-mode events stay silent; dual delivery and RDP grants cannot widen the route.");
    Require(apiFixture.Replies.Count(item => item.MessageId == "lookup-rejected") == 1 &&
        LogBus.Diagnostics.Contains("QQ 群聊 ID 回复失败 · HTTP 400 · QQ 错误码 304103") &&
        LogBus.Diagnostics.All(line => !line.Contains(newMember)),
        "A failed passive reply is reported with a safe Tencent error code and has no follow-up send.");

    var scoped = configuration with { WebhookEnabled = true, Scope = new("session-a", "USER-A"), Grants =
    [
        new(personal, "session-a", "user-a", BotPermission.Actions | BotPermission.Rdp | BotPermission.Screenshot | BotPermission.FlowPictures),
        new(personal, "session-b", "user-b", BotPermission.Actions | BotPermission.Rdp | BotPermission.Screenshot | BotPermission.FlowPictures),
        new(personal, "session-a", "replacement", BotPermission.Actions | BotPermission.Rdp | BotPermission.Screenshot | BotPermission.FlowPictures),
    ] };
    session.Update(scoped);
    await Command("private-group-picture", null, personal, "配置组状态");
    Require(apiFixture.Replies.Any(reply => reply is { MessageId: "private-group-picture", IsGroup: false, MessageType: 7 }) &&
        ModuleMessaging.OverviewRequests.Last() == ("session-a", false), "A session-scoped bot returns the configured user's group card.");
    await Command("private-overview-denied", null, personal, "运行概况 乙会话");
    Require(ModuleMessaging.OverviewRequests.Count == 1, "A named request cannot cross the private bot's session scope.");
    const string noGrant = "private-without-any-grant";
    Require((await Command("private-alias", null, noGrant, "/获取id")).Contains(noGrant)
        && (await Command("private-identity", null, noGrant, "我的ID")).Contains(noGrant),
        "Private identity lookup replies using the C2C author OpenID and the message ID even without any commands grant.");
    await Post("private-lookup-rejected", null, noGrant, "我的ID");
    await Command("drain-private-identity", null, noGrant, "我的ID");
    Require(apiFixture.Replies.Count(item => item.MessageId == "private-lookup-rejected") == 1 &&
        LogBus.Diagnostics.Contains("QQ 私聊 ID 回复失败 · HTTP 400 · QQ 错误码 304103") &&
        LogBus.Diagnostics.All(line => !line.Contains(noGrant)),
        "A failed private lookup reports the Tencent reply code without leaking the recipient or retrying as a proactive message.");
    Require((await Command("start-scoped", group, member, "启动本会话")).Contains("已记录启动 session-a") &&
        (await Command("scoped-other-target", group, member, "启动RDP session-b")).Contains("已授权", StringComparison.Ordinal) &&
        ModuleMessaging.Calls.Count == 3, "The scoped group shortcut executes exactly the independently granted session.");
    Require((await Command("scoped-other-member", group, newMember, "启动本会话")).Contains("没有获准", StringComparison.Ordinal) &&
        ModuleMessaging.Calls.Count == 3, "Binding a bot to a session grants no member access.");
    string privateMenu = await Command("private-menu", null, personal, "当前会话");
    Require(privateMenu.Contains("甲会话", StringComparison.Ordinal) && !privateMenu.Contains("乙会话", StringComparison.Ordinal),
        "A scoped bot with broader saved personal grants shows only its one account.");
    Require((await Command("private-start", null, personal, "启动本会话")).Contains("已记录启动 session-a") && ModuleMessaging.Calls.Count == 4,
        "The personal shortcut uses the bot scope and the recipient's separate RDP permission.");
    string actions = await Command("private-actions", null, personal, "动作列表");
    string mixedAction = await Command("private-mixed-action", null, personal, "执行 mixed");
    Require(actions.Contains("单会话", StringComparison.Ordinal) && !actions.Contains("跨会话", StringComparison.Ordinal) &&
        mixedAction.Contains("动作列表", StringComparison.Ordinal) && ModuleMessaging.ActionsRun.IsEmpty,
        "A mixed-session action cannot run or appear in a session-specific action list.");
    Require(await Command("private-allowed-action", null, personal, "执行 single") == "已记录动作 single" &&
        ModuleMessaging.ActionsRun.ToArray().SequenceEqual(["single"]), "An action confined to the scoped session is usable.");

    string picture = await Command("private-picture", null, personal, "截图");
    string otherPicture = await Command("private-other-picture", null, personal, "截图 session-b");
    Require(picture == "fixture-image" && otherPicture.Contains("授权", StringComparison.Ordinal) &&
        ModuleMessaging.Captures.ToArray().SequenceEqual(["session-a", "session-a"]), "The startup image and no-argument screenshot use only the scoped target.");
    var other = ModuleMessaging.Targets().Single(t => t.Id == "session-b");
    var staleRecipients = (scoped with { Scope = null }).FlowRecipients(other.Id, other.User, true, true);
    var deliveries = await session.SendFlowNotificationAsync(other, staleRecipients, "secret sample", [255, 216, 255, 217], token);
    Require(deliveries == (0, 0, staleRecipients.Text.Length + staleRecipients.Images.Length),
        "An automation's stale global recipients cannot send text or pictures outside the current scope.");
    int notices = apiFixture.Replies.Count;
    await session.NotifyAsync(other, "user-b", "wrong session", token);
    await session.NotifyAsync(null, "user-a", "unresolved session", token);
    Require(apiFixture.Replies.Count == notices, "Scoped account notices require the source to be identified as the exact scoped session.");
    var matching = BotSession.ResolveNoticeTarget("User-a");
    await session.NotifyAsync(matching, "User-a", "right session", token);
    Require(apiFixture.Replies.Count == notices + 2 && apiFixture.Replies.Last().Content == "right session",
        "The scoped source still delivers to configured recipients.");

    ModuleMessaging.FirstUser = "replacement";
    Require((await Command("reused-id", null, personal, "当前会话")).Contains("暂无", StringComparison.Ordinal) &&
        (await Command("reused-group-id", group, member, "启动本会话")).Contains("没有获准", StringComparison.Ordinal) &&
        ModuleMessaging.Calls.Count == 4, "Reusing an account ID with a different Windows user cannot expand the bot scope.");
    ModuleMessaging.FirstUser = "user-a";
    ModuleMessaging.BeforeRdpAuthorization = () => session.Update(scoped with { Scope = new("session-b", "user-b") });
    await Post("changed-before-side-effect", group, member, "启动本会话");
    await Command("after-change-drain", group, member, "我的ID");
    Require(ModuleMessaging.Calls.Count == 4 && apiFixture.Replies.All(item => item.MessageId != "changed-before-side-effect"),
        "Changing scope at the actual RDP dispatch invalidates both the operation and its success reply.");
    await CheckManagersAsync();
    await CheckPublicHelpAsync();
    await CheckPrivateSessionChoiceAsync();
    await CheckNativeFallbackChoiceAsync();
    await CheckPendingPrivateChoiceAsync();
    await CheckRdpReceiptsAsync();
    await CheckRdpRestartAsync();
    Console.WriteLine("QQ group and personal webhook → BotSession → public help, fake actions, notices, screenshots and RDP integration passed.");
}
finally { await session.StopAsync(); }

async Task CheckManagersAsync()
{
    const string privateManager = "private-manager";
    const string groupManager = "group-manager";
    const string addedMember = "manually-added-member";
    const string legacyRecipient = "legacy-notification-recipient";
    const string legacyRestricted = "legacy-limited-private";
    var configured = configuration with
    {
        WebhookEnabled = true,
        Notifications = [.. configuration.Bindings, new(new(QqDestinationKind.Personal, privateManager), ""),
            new(new(QqDestinationKind.Personal, legacyRecipient), "")],
        PrivateManagers = [privateManager],
        GroupManagers = [new(group, groupManager), new(group, addedMember)],
        Grants = [new(legacyRestricted, "session-a", "user-a", BotPermission.Actions)]
    };
    var global = JsonSerializer.Deserialize<BotConfig>(JsonSerializer.Serialize(configured))!;
    Require(global.PrivateManagers!.SequenceEqual([privateManager]) &&
        global.GroupManagers!.SequenceEqual(configured.GroupManagers!), "The persisted new manager lists survive restarts separately from old grants.");
    session.Update(global);
    var future = new MessagingTarget("session-future", "新增会话", "future-user", false);
    ModuleMessaging.AdditionalTarget = future;
    var menu = await Command("manager-global-menu", null, privateManager, "会话");
    for (int page = 0; page < 3 && !menu.Contains("新增会话"); page++)
        menu = await Command($"manager-global-menu-{page}", null, privateManager, "会话下一页");
    Require(menu.Contains("新增会话", StringComparison.Ordinal),
        "A global private manager sees an account added at runtime after the bot was configured.");
    Require(await Command("manager-private-action", null, privateManager, "执行 mixed") == "已记录动作 mixed" &&
        await Command("manager-private-picture", null, privateManager, "截图 session-future") == "fixture-image" &&
        (await Command("manager-added-group-member", group, addedMember, "启动RDP session-future")).Contains("已记录启动 session-future"),
        "A private manager can use normal private capabilities and an added group manager can use group RDP on the newly available account.");
    Require(global.FlowRecipients(future.Id, future.User, true, true).Images.SequenceEqual([privateManager]),
        "Only the private manager gets default automation pictures in scope.");
    int controls = ModuleMessaging.Calls.Count;
    Require((await Command("group-manager-tool-select", group, groupManager, "选会话 甲会话")).Contains("已选择 甲会话") &&
        (await Command("group-rdp-submenu", group, groupManager, "RDP")).Contains("启动RDP / 重启RDP / 注销RDP") &&
        ModuleMessaging.Calls.Count == controls, "Opening the RDP submenu does not execute a command.");
    Require((await Command("group-tools-list", group, groupManager, "快捷动作")).Contains("单会话") &&
        (await Command("group-tools-run", group, groupManager, "群动作 1")) == "已记录动作 single",
        "A group manager can run an action offered for the selected session.");
    Require((await Command("group-screenshot-warning", group, groupManager, "截图")).Contains("截图会发到本群") &&
        (await Command("group-screenshot-send", group, groupManager, "截图到本群")) == "fixture-image" &&
        ModuleMessaging.Captures.Last() == "session-a", "A group screenshot is explicit and targets the selected session.");

    await Post("private-manager-not-in-group", group, privateManager, "启动RDP session-a");
    await Post("member-in-other-bound-group", otherGroup, groupManager, "启动RDP session-a");
    string groupManagerHint = await Command("group-manager-not-private", null, groupManager, "启动RDP session-a");
    string notificationHint = await Command("legacy-recipient-not-manager", null, legacyRecipient, "启动RDP session-a");
    await Post("group-manager-no-private-actions", group, groupManager, "执行 mixed");
    Require((await Command("group-manager-own-id", group, groupManager, "我的ID")).EndsWith(groupManager, StringComparison.Ordinal) &&
        ModuleMessaging.Calls.Count == controls &&
        groupManagerHint.Contains("生成绑定 ID") && notificationHint.Contains("设为管理员") &&
        !groupManagerHint.Contains("session-a") && !notificationHint.Contains("session-a") &&
        apiFixture.Replies.All(reply => reply.MessageId != "group-manager-no-private-actions"),
        "Management does not cross private/group identity or group boundaries, and existing notification recipients are not promoted.");
    var target = ModuleMessaging.Targets().Single(target => target.Id == "session-a");
    var privateRecipient = new QqDestination(QqDestinationKind.Personal, privateManager);
    var filtered = global with { Notifications = global.Bindings.Select(binding => binding.Recipient == privateRecipient
        ? binding with { AccountFilter = target.User } : binding).ToArray() };
    session.Update(filtered);
    var selected = filtered.FlowRecipients(target.Id, target.User, true, true);
    var excluded = filtered.FlowRecipients(future.Id, future.User, true, true);
    Require(selected.Text.Contains(privateRecipient) && selected.Images.Contains(privateManager) &&
        !excluded.Text.Contains(privateRecipient) && !excluded.Images.Contains(privateManager) &&
        await Command("manager-direct-picture-outside-notice-filter", null, privateManager, "截图 session-future") == "fixture-image",
        "A Windows account filter limits background notices and images while the global manager can still take a screenshot on request.");
    await session.NotifyAsync(future, future.User, "outside-notice-filter", token);
    await session.NotifyAsync(target, target.User, "inside-notice-filter", token);
    Require(apiFixture.Replies.Where(reply => reply.Destination == privateManager).All(reply => reply.Content != "outside-notice-filter") &&
        apiFixture.Replies.Any(reply => reply.Destination == privateManager && reply.Content == "inside-notice-filter") &&
        await session.SendFlowPicturesAsync(future.Id) == (0, 0) && await session.SendFlowPicturesAsync(target.Id) == (1, 0),
        "Subscription notices and automated screenshots use the same saved recipient filter.");
    var legacyOverride = filtered with { Grants = [.. filtered.Grants,
        new(privateManager, future.Id, future.User, BotPermission.Notifications | BotPermission.FlowPictures)] };
    Require(legacyOverride.AllowsNotification(privateRecipient, future.Id, future.User) &&
        legacyOverride.AllowsFlowPicture(privateManager, future.Id, future.User), "Explicit legacy per-account grants keep their original behavior.");
    session.Update(filtered with { Notifications = filtered.Bindings.Select(binding => binding.Recipient == privateRecipient
        ? binding with { AccountFilter = future.User } : binding).ToArray() });
    Require(await session.SendFlowNotificationAsync(target, new([privateRecipient], [privateManager]),
        "stale-recipient-plan", [255, 216, 255, 217], token) == (0, 0, 2) &&
        apiFixture.Replies.All(reply => reply.Content != "stale-recipient-plan"),
        "Changing the filter blocks the old text and screenshot plan at send time.");
    session.Update(global);

    var otherBot = global with { AppId = "22222222", PrivateManagers = null, GroupManagers = null };
    Require(!BotSession.Has(otherBot, privateManager, target, BotPermission.Rdp) &&
        !otherBot.HasGroupRdpPermission(new(group, groupManager), target.Id, target.User) &&
        BotSession.Has(global, legacyRestricted, target, BotPermission.Actions) &&
        !BotSession.Has(global, legacyRestricted, target, BotPermission.Rdp) &&
        !BotSession.Has(global, legacyRestricted, future, BotPermission.Actions),
        "Managers are specific to each robot and old grants retain their original target and permissions.");

    await Post("manager-primary-rdp", group, groupManager, $"启动RDP {QuickActionPlan.PrimaryId}");
    string prompt = await Command("manager-logout-prompt", group, groupManager, "注销RDP session-future");
    Require(prompt.Contains("「确认注销」") && ModuleMessaging.Calls.Count == controls, "Group managers cannot control the primary session and logout still needs confirmation.");
    const string confirmation = "确认注销";
    await Command("manager-confirm-in-wrong-group", otherGroup, groupManager, confirmation);
    Require(ModuleMessaging.Calls.Count == controls &&
        await Command("manager-confirm-in-original-group", group, groupManager, confirmation) == "已记录注销 session-future",
        "Confirming a manager's logout works only for the same sender in the original group.");
    controls = ModuleMessaging.Calls.Count;

    var scopedManagers = global with { Scope = new("session-a", "USER-A") };
    session.Update(scopedManagers);
    var scopedMenu = await Command("manager-scoped-menu", null, privateManager, "当前会话");
    Require(scopedMenu.Contains("甲会话", StringComparison.Ordinal) && !scopedMenu.Contains("新增会话", StringComparison.Ordinal) &&
        !scopedManagers.FlowRecipients(future.Id, future.User, true, true).Images.Any(),
        "The same manager lists follow the top-level scope for commands and automation.");
    ModuleMessaging.FirstUser = "replacement";
    await Post("manager-wrong-windows-user", group, groupManager, "启动本会话");
    Require((await Command("manager-missing-scoped-target", null, privateManager, "当前会话")).Contains("暂无", StringComparison.Ordinal) &&
        ModuleMessaging.Calls.Count == controls, "Matching only the target ID cannot control a replaced Windows user.");
    ModuleMessaging.FirstUser = "user-a";
    ModuleMessaging.BeforeRdpAuthorization = () => session.Update(scopedManagers with { PrivateManagers = [] });
    await Post("manager-revoked-at-dispatch", null, privateManager, "启动本会话");
    await Command("drain-manager-revocation", group, groupManager, "我的ID");
    Require(ModuleMessaging.Calls.Count == controls &&
        apiFixture.Replies.All(reply => reply.MessageId != "manager-revoked-at-dispatch"),
        "Revocation just before the side effect suppresses both execution and the success reply.");
    var unbound = global with { Notifications = [] };
    Require(!BotSession.Has(unbound, privateManager, target, BotPermission.Rdp) &&
        !unbound.HasGroupRdpPermission(new(group, groupManager), target.Id, target.User) &&
        !BotSession.Has(global with { WebhookEnabled = false }, privateManager, target, BotPermission.Rdp) &&
        !(global with { GroupCommandsEnabled = false }).HasGroupRdpPermission(new(group, groupManager), target.Id, target.User),
        "An orphaned manager or a disabled command switch cannot authorize control.");
    ModuleMessaging.AdditionalTarget = null;
}

async Task CheckPublicHelpAsync()
{
    const string visitor = "sender-without-binding", oldRecipient = "notification-only-recipient", manager = "help-manager";
    const string fullGroup = "GROUP_MESSAGE_CREATE";
    var self = new[] { new { member_openid = "fixture-bot", is_you = true, scope = "single" } };
    var other = new[] { new { member_openid = "different-bot", is_you = false, scope = "single" } };
    var all = new[] { new { member_openid = "all", is_you = true, scope = "all" } };
    int controls = ModuleMessaging.Calls.Count, actions = ModuleMessaging.ActionsRun.Count, captures = ModuleMessaging.Captures.Count;
    var open = configuration with { WebhookEnabled = true, Grants = [], Notifications = [], GroupRdpGrants = [] };
    session.Update(open);
    string privateHelp = await Command("help-first-private", null, visitor, "菜单");
    string groupHelp = await Command("help-first-group", unboundGroup, visitor, "<qqbot-at-user id=\"fixture-bot\" /> ／帮助", fullGroup, self);
    Require(privateHelp.Contains("我的ID") && privateHelp.Contains("生成绑定 ID") && privateHelp.Contains("本私聊") &&
        groupHelp.Contains("我的ID") && groupHelp.Contains("生成绑定 ID") && groupHelp.Contains("@机器人") &&
        !privateHelp.Contains("动作列表") && !privateHelp.Contains("启动RDP") && !groupHelp.Contains("启动RDP") &&
        !groupHelp.Contains(visitor) && !groupHelp.Contains(unboundGroup),
        "An unbound private sender and group get actionable help with no privileged details.");
    Require(apiFixture.Replies.Any(reply => reply.MessageId == "help-first-private" && !reply.IsGroup && reply.MessageType == 0) &&
        apiFixture.Replies.Any(reply => reply.MessageId == "help-first-group" && reply.IsGroup && reply.MessageType == 0) &&
        ReferenceEquals(session.Config, open) && open.Bindings.Length == 0,
        "Direct and group help are passive text replies to the original message and don't create a binding.");
    Require(await Command("help-private-slash", null, visitor, " /菜单 ") == privateHelp &&
        await Command("help-private-alias", null, visitor, "帮助") == privateHelp,
        "All public private-help spellings produce the same actionable response.");

    await Post("help-first-group", unboundGroup, visitor, "帮助");
    await Post("help-other-mention", unboundGroup, visitor, "<@different-bot> 帮助", fullGroup, other);
    await Post("help-contradictory-mention", unboundGroup, visitor, "<@different-bot> 帮助", fullGroup, self);
    await Post("help-all-mention", unboundGroup, visitor, "<@all> 帮助", fullGroup, all);
    await Post("help-unaddressed", unboundGroup, visitor, "帮助", fullGroup);
    await Post("help-chat-text", unboundGroup, visitor, "帮助我看看", mentions: self);
    await Command("help-drain-mentions", null, visitor, "我的ID");
    Require(apiFixture.Replies.Count(reply => reply.MessageId == "help-first-group") == 1 &&
        apiFixture.Replies.All(reply => reply.MessageId is not ("help-other-mention" or "help-contradictory-mention" or
            "help-all-mention" or "help-unaddressed" or "help-chat-text")),
        "Only an exact group query directed at the robot is accepted and dual envelopes get one reply.");

    var withManagers = open with
    {
        Notifications = [new(new(QqDestinationKind.Group, group), ""), new(new(QqDestinationKind.Personal, oldRecipient), ""),
            new(new(QqDestinationKind.Personal, manager), "")],
        Grants = [new(oldRecipient, "session-a", "user-a", BotPermission.Notifications)],
        PrivateManagers = [manager], GroupManagers = [new(group, manager)],
    };
    session.Update(withManagers);
    var oldHelp = await Command("help-legacy-notice", null, oldRecipient, "菜单");
    var memberHelp = await Command("help-bound-ordinary-group", group, visitor, "<@fixture-bot> /菜单", mentions: self);
    Require(oldHelp.StartsWith(privateHelp, StringComparison.Ordinal) && oldHelp.Contains("设为管理员") && !oldHelp.Contains("甲会话") &&
        memberHelp.Contains("本群已绑定") && memberHelp.Contains("没有可用的群聊管理权限") &&
        !memberHelp.Contains("生成绑定 ID") && !memberHelp.Contains("启动RDP"),
        "A notification-only recipient and a bound group's ordinary members still only see public help.");
    string globalPrivate = await Command("help-global-private", null, manager, "帮助");
    string globalGroup = await Command("help-global-group", group, manager, "菜单");
    Require(globalPrivate.Contains("选择会话") && globalPrivate.Contains("状态：查看已选会话") && globalPrivate.Contains("截图 会话名或ID") &&
        globalPrivate.Contains("执行 动作名") && globalPrivate.Contains("启动RDP") && globalPrivate.Contains("确认注销") &&
        globalGroup.Contains("启动RDP") && globalGroup.Contains("确认注销") && !globalGroup.Contains("动作列表") &&
        globalGroup.Contains("截图到本群") && globalGroup.Contains("快捷动作") && !globalGroup.Contains("生成绑定 ID") &&
        !globalGroup.Contains("甲会话") && !globalGroup.Contains("session-a") && !globalGroup.Contains(manager),
        "Global help shows only available command categories and never posts account, action or member IDs into the group.");

    session.Update(withManagers with { Scope = new("session-a", "USER-A") });
    string scopedPrivate = await Command("help-scoped-private", null, manager, "菜单");
    string scopedGroup = await Command("help-scoped-group", group, manager, "菜单");
    Require(scopedPrivate.Contains("当前会话") && scopedPrivate.Contains("截图：") && scopedPrivate.Contains("启动本会话") &&
        !scopedPrivate.Contains("启动RDP") && scopedGroup.Contains("当前会话") && scopedGroup.Contains("注销本会话") &&
        !scopedGroup.Contains("甲会话") && !scopedGroup.Contains("启动RDP"),
        "A selected session gives private and group managers the matching scoped commands.");

    session.Update(withManagers with { Scope = new("session-a", "replaced-user") });
    var missingTarget = await Command("help-missing-target", null, manager, "菜单");
    Require(missingTarget.Contains("暂无可用的已授权会话") && missingTarget.Contains("生成绑定 ID") && !missingTarget.Contains("启动本会话") &&
        (await Command("help-group-missing-target", group, manager, "菜单")).Contains("当前没有可操作的 RDP 会话"),
        "Help still answers when the saved scope no longer resolves and omits inapplicable commands.");

    session.Update(open with { WebhookEnabled = false });
    await Post("help-private-disabled", null, visitor, "菜单");
    await Command("help-drain-private-disabled", group, visitor, "菜单");
    session.Update(open with { GroupCommandsEnabled = false });
    await Post("help-group-disabled", group, visitor, "菜单");
    await Post("help-group-full-disabled", group, visitor, "<@fixture-bot> /菜单", fullGroup, self);
    await Command("help-drain-group-disabled", null, visitor, "菜单");
    Require(apiFixture.Replies.All(reply => reply.MessageId is not ("help-private-disabled" or "help-group-disabled" or "help-group-full-disabled")),
        "Each disabled command channel stays silent while the other can answer.");

    session.Update(open);
    await Post("private-help-rejected", null, visitor, "菜单");
    await Post("group-help-rejected", unboundGroup, visitor, "帮助");
    await Command("help-drain-api-failure", null, visitor, "我的ID");
    Require(apiFixture.Replies.Count(reply => reply.MessageId is "private-help-rejected" or "group-help-rejected") == 2 &&
        LogBus.Diagnostics.Contains("QQ 私聊 菜单 回复失败 · HTTP 400 · QQ 错误码 304103") &&
        LogBus.Diagnostics.Contains("QQ 群聊 菜单 回复失败 · HTTP 400 · QQ 错误码 304103") &&
        LogBus.Diagnostics.All(line => !line.Contains(visitor) && !line.Contains(unboundGroup) && !line.Contains("生成绑定 ID")) &&
        ModuleMessaging.Calls.Count == controls && ModuleMessaging.ActionsRun.Count == actions && ModuleMessaging.Captures.Count == captures,
        "A QQ rejection is reported without user IDs, reply contents, a second send or any management side effect.");
}

async Task CheckPrivateSessionChoiceAsync()
{
    const string manager = "choice-manager", limited = "choice-restricted", noticeOnly = "choice-notice", visitor = "choice-visitor";
    var global = configuration with
    {
        WebhookEnabled = true,
        Notifications = [..configuration.Bindings, new(new(QqDestinationKind.Personal, manager), ""), new(new(QqDestinationKind.Personal, noticeOnly), "")],
        PrivateManagers = [manager],
        Grants = [new(limited, "session-a", "user-a", BotPermission.Screenshot), new(limited, "session-b", "user-b", BotPermission.Rdp),
            new(noticeOnly, "session-c", "user-c", BotPermission.Notifications)],
    };
    session.Update(global);
    int operations = ModuleMessaging.Calls.Count;
    int captures = ModuleMessaging.Captures.Count;
    var limitedMenu = await Choice("limited-help", "菜单", limited);
    var limitedList = await Choice("limited-list", "选择会话", limited);
    Require(limitedMenu.Contains("选择会话") && limitedList.Contains("1. 甲会话 · 在线") &&
        limitedList.Contains("2. 乙会话 · 离线") && !limitedList.Contains("未授权会话") && !limitedList.Contains("session-"),
        "The limited person's menu and current numbered list show only allowed targets with live online status.");

    string[] buttons = ["选择会话", "当前会话", "状态", "截图", "动作列表", "启动RDP", "注销RDP", "启动本会话", "注销本会话"];
    for (int index = 0; index < buttons.Length; index++)
    {
        var unboundHint = await Choice($"unbound-{index}", buttons[index], visitor);
        var noticeHint = await Choice($"notice-{index}", buttons[index], noticeOnly);
        Require(unboundHint.Contains("生成绑定 ID") && noticeHint.Contains("设为管理员") &&
            !unboundHint.Contains("会话 · ") && !noticeHint.Contains("会话 · ") && !noticeHint.Contains("session-c"),
            "Native buttons give unbound and notification-only people a next step without disclosing sessions.");
    }
    string numbered = await Choice("numbered-choice", "选择会话 2", limited);
    Require(numbered.Contains("已选择 乙会话") &&
        await Choice("selected-status", "状态", limited) == "乙会话 · 离线" &&
        (await Choice("selected-start", "启动RDP", limited)).Contains("已记录启动 session-b") &&
        ModuleMessaging.Calls.Count == operations + 1,
        "The global user chooses the shown number and operates only that permitted selection.");

    await Post("choice-without-prompt", null, manager, "2");
    string managerStatus = await Choice("manager-no-own-selection", "状态", manager);
    Require(managerStatus.Contains("尚未选定") && !apiFixture.Replies.Any(reply => reply.MessageId == "choice-without-prompt"),
        "Another private sender cannot reuse the selection or send a bare number without a pending list.");
    Require((await Command("choice-does-not-cross-group", group, limited, "选择会话 2")).Contains("没有获准") &&
        await Choice("private-keeps-choice", "状态", limited) == "乙会话 · 离线",
        "A group without RDP permission cannot consume a selection or alter the member's private target.");

    var pending = await Choice("selected-logoff-prompt", "注销RDP", limited);
    Require(pending.Contains("「确认注销」") && !pending.Contains("session-b") && ModuleMessaging.Calls.Count == operations + 1,
        "A selected logout still requires confirmation and has no immediate effect.");
    Require((await Choice("selection-by-name", "选择会话 甲会话", limited)).Contains("已选择 甲会话") &&
        (await Choice("outdated-confirmation", "确认注销", limited)).Contains("没有等待确认"),
        "Changing the selected session discards the previous logout confirmation.");
    Require(await Choice("selected-screenshot", "截图", limited) == "fixture-image" &&
        ModuleMessaging.Captures.Last() == "session-a" && ModuleMessaging.Captures.Count == captures + 1 &&
        (await Choice("explicit-denial", "启动RDP session-c", limited)).Contains("授权") && ModuleMessaging.Calls.Count == operations + 1,
        "Selected screenshot and explicit RDP targets use the current command-specific rights.");
    var rdpOffer = await Choice("choose-rdp-after-picture-target", "启动RDP", limited);
    Require(rdpOffer.Contains("请先选择有 RDP 授权") && rdpOffer.Contains("1. 乙会话") && !rdpOffer.Contains("甲会话") &&
        (await Choice("relative-number", "1", limited)).Contains("已选择 乙会话"),
        "An inapplicable selection offers the valid RDP choices and accepts its immediate numeric reply.");

    var extra = new MessagingTarget("session-choice-new", "新加选择会话", "new-user", true);
    ModuleMessaging.AdditionalTarget = extra;
    var withNew = await Choice("fresh-added-targets", "选择会话", manager);
    var extraChoice = Regex.Match(withNew, @"(?m)^([0-9]+)\. 新加选择会话 · 在线$");
    for (int page = 0; page < 3 && !extraChoice.Success; page++)
    {
        withNew = await Choice($"fresh-page-{page}", "会话下一页", manager);
        extraChoice = Regex.Match(withNew, @"(?m)^([0-9]+)\. 新加选择会话 · 在线$");
    }
    Require(extraChoice.Success, "A newly available account appears on the next live list.");
    ModuleMessaging.AdditionalTarget = new("session-choice-replaced", "替代会话", "another-new-user", false);
    var removedSlot = await Choice("removed-numbered-slot", extraChoice.Groups[1].Value, manager);
    Require(removedSlot.Contains("重新选择") && !removedSlot.Contains("已选择 替代会话"),
        "Deleting the displayed target and adding another at the same number does not redirect the old numeric reply.");
    Require((await Choice("choose-explicit-new-id", "选择会话 session-choice-replaced", manager)).Contains("已选择 替代会话"),
        "The user can choose the current target by explicit ID.");
    ModuleMessaging.AdditionalTarget = null;
    Require((await Choice("delete-selected", "截图", manager)).Contains("请先选择") && ModuleMessaging.Captures.Count == captures + 1,
        "Deleting a selected target prevents a screenshot in another session.");

    await Choice("cancel-after-deletion", "取消", manager);
    Require((await Choice("select-before-owner-change", "选择会话 user-a", manager)).Contains("已选择 甲会话"),
        "A Windows session name can identify the currently granted target.");
    ModuleMessaging.BeforeRdpAuthorization = () => ModuleMessaging.FirstUser = "changed-user";
    Require((await Choice("same-id-changed-at-rdp", "启动RDP", manager)).Contains("操作未完成") &&
        (await Choice("same-id-no-stale-selection", "状态", manager)).Contains("尚未选定") && ModuleMessaging.Calls.Count == operations + 1,
        "An account change at the side-effect boundary rejects both the in-flight operation and stale selection.");
    ModuleMessaging.FirstUser = "user-a";

    session.Update(global with { Scope = new("session-a", "user-a") });
    Require(await Choice("scoped-direct-status", "当前会话", manager) == "甲会话 · 在线" &&
        await Choice("scoped-direct-picture", "截图", manager) == "fixture-image" &&
        await Choice("scoped-direct-start", "启动本会话", manager) == "已记录启动 session-a" &&
        (await Choice("scoped-no-extra-picker", "选择会话 session-b", manager)).Contains("已指定会话，无需选择"),
        "A scoped robot uses its saved target directly and cannot switch scope by private command.");
    await WaitFor(() => apiFixture.Replies.Count(reply => reply.MessageId == "choice-scoped-direct-start") == 2);
    session.Update(global with { PrivateManagers = [] });
    Require((await Choice("revoked-private-no-target", "启动RDP", manager)).Contains("设为管理员") &&
        ModuleMessaging.Calls.Count == operations + 2 && ModuleMessaging.Captures.Count == captures + 3,
        "Revoked administration cannot use the earlier selection or leak session names.");

    Task<string> Choice(string id, string input, string sender) => Command("choice-" + id, null, sender, input);
}

async Task CheckNativeFallbackChoiceAsync()
{
    const string owner = "native-fallback-owner";
    var global = configuration with
    {
        WebhookEnabled = true,
        Notifications = [..configuration.Bindings, new(new(QqDestinationKind.Personal, owner), "")],
        PrivateManagers = [owner],
    };
    session.Update(global);
    var duplicate = new MessagingTarget("native-third", "甲会话", "other-account", true);
    ModuleMessaging.AdditionalTarget = duplicate;
    int captures = ModuleMessaging.Captures.Count;
    int controls = ModuleMessaging.Calls.Count;
    try
    {
        var list = await Native("start", "选择会话");
        Require(list.Contains("（1/2") && list.Contains("1. 甲会话（user-a）") && list.Contains("4. 主会话") &&
            !list.Contains("session-") && !list.Contains("确认选择"), "Text fallback gives four named targets without database IDs or redundant controls.");
        Require((await Native("old-select", "选择第2项")).Contains("旧菜单") &&
            (await Native("old-confirm", "确认选择")).Contains("旧菜单") &&
            (await Native("select", "2")).Contains("已选择 乙会话"), "Old fixed buttons cannot select or consume the fresh numbered prompt.");
        await Native("fresh", "选择会话");
        var next = await Native("page", "下一页");
        Require(next.Contains("（2/2") && next.Contains("1. 甲会话（other-account）") && !next.Contains("native-third"),
            "Text pagination keeps same-name targets distinguishable without exposing their internal IDs.");
        ModuleMessaging.AdditionalTarget = duplicate with { Name = "改名后的同一会话" };
        Require(!(await Native("renamed", "1")).Contains("已选择") && ModuleMessaging.Calls.Count == controls
            && ModuleMessaging.Captures.Count == captures, "A renamed target invalidates the old numbered page without side effects.");
        await Native("expiring", "选择会话");
        Interlocked.Add(ref choiceClock, 120_000);
        Require((await Native("expired", "1")).Contains("已超时"), "Expired numbered prompts cannot select an account.");

        var controller = new QqRdpCommands();
        int recorded = 0;
        Task<QqRdpCommands.Reply> Rdp(string command, string arg, MessagingTarget target) => controller.ExecuteAsync(
            new(null, owner), command, arg, [target], _ => true, _ => "fixture-logoff-stamp",
            (_, _, _, _, _) =>
            {
                recorded++;
                return Task.FromResult((true, "fixture-logoff"));
            }, token);
        var prior = await Rdp("注销RDP", duplicate.Id, duplicate);
        prior.PromptDelivered!();
        var replacement = duplicate with { Id = "fresh-logoff", Name = "另一个账号" };
        var fresh = await Rdp("注销RDP", replacement.Id, replacement);
        fresh.PromptDelivered!();
        Require((await Rdp("确认注销", prior.ConfirmButton!.Split(' ')[1], replacement)).Text.Contains("已失效") && recorded == 0,
            "An old clickable logout confirmation cannot consume or act on a new logout.");
        Require((await Rdp("确认注销", fresh.ConfirmButton!.Split(' ')[1], replacement)).Text == "fixture-logoff" && recorded == 1,
            "The fresh clickable logout confirmation executes only its pending target.");
    }
    finally { ModuleMessaging.AdditionalTarget = null; }

    Task<string> Native(string name, string command) => Command("native-" + name, null, owner, command);
}

async Task CheckPendingPrivateChoiceAsync()
{
    const string asker = "pending-choice-asker", peerAsker = "pending-choice-peer";
    var global = configuration with
    {
        WebhookEnabled = true,
        Notifications = [..configuration.Bindings, new(new(QqDestinationKind.Personal, asker), ""),
            new(new(QqDestinationKind.Personal, peerAsker), "")],
        PrivateManagers = [asker, peerAsker],
    };
    session.Update(global);
    int captures = ModuleMessaging.Captures.Count;
    int actions = ModuleMessaging.Calls.Count;

    int runs = ModuleMessaging.ActionsRun.Count;
    var actionPicker = await Command("action-picker", null, asker, "动作列表");
    var secondSession = await Command("action-picker-select", null, asker, "2");
    Require(actionPicker.Contains("请选择要查看快捷动作的会话") &&
        secondSession.Contains("已选择 乙会话") && secondSession.Contains("跨会话") && !secondSession.Contains("单会话") &&
        ModuleMessaging.ActionsRun.Count == runs, "Choosing a session shows its authorized actions without running them.");
    var firstSession = await Command("action-picker-change", null, asker, "选择会话 甲会话");
    var selectedActions = await Command("action-picker-repeat", null, asker, "动作列表");
    Require(firstSession == "已选择 甲会话 · 在线。" && selectedActions.Contains("单会话") &&
        !selectedActions.Contains("请选择会话"), "Normal selection only changes the target; the action menu lists its actions on request.");
    var picturePrompt = await Command("action-photo-offer", null, asker, "执行 photo");
    Require(picturePrompt.Contains("5秒后截图") && picturePrompt.Contains("10秒后截图") &&
        ModuleMessaging.Captures.Count == captures, "Successful actions offer two delays without automatically capturing.");
    await Post("action-photo-five", null, asker, "5秒后截图");
    var duplicatePhoto = await Command("action-photo-duplicate", null, asker, "10秒后截图");
    Require(duplicatePhoto.Contains("已失效") && ModuleMessaging.Captures.Count == captures,
        "The first choice consumes the offer, and the dispatcher remains responsive during the delay.");
    await WaitFor(() => apiFixture.Replies.Any(reply => reply.MessageId == "action-photo-five" && reply.Content == "fixture-image"));
    Require(ModuleMessaging.Captures.Count == ++captures && ModuleMessaging.Captures.Last() == "session-a",
        "The delayed image is captured in the action's session and returned to the original private chat.");
    session.Update(global);

    string list = await Command("pending-screenshot-list", null, asker, "截图");
    Require(list.Contains("选定后会直接回复截图") && list.Contains("1. 甲会话") && !list.Contains("已选择"),
        "Screenshot explicitly discloses that the follow-up delivers a picture.");
    await Post("pending-peer-number", null, peerAsker, "1");
    await Command("pending-peer-drain", null, peerAsker, "我的ID");
    Require(!apiFixture.Replies.Any(reply => reply.MessageId == "pending-peer-number") && ModuleMessaging.Captures.Count == captures,
        "Another private sender cannot consume pending screenshot context.");
    await CheckPendingChoiceViaGatewayAsync(global, asker);
    captures++;

    await ExpectPicture("pending-bare-number", "1", "session-a", ++captures);
    await Post("pending-bare-number", null, asker, "1");
    await Post("pending-another-number", null, asker, "1");
    await Command("pending-repeat-drain", null, asker, "我的ID");
    Require(apiFixture.Replies.Count(item => item.MessageId == "pending-bare-number") == 1 &&
        !apiFixture.Replies.Any(item => item.MessageId == "pending-another-number") && ModuleMessaging.Captures.Count == captures,
        "Duplicate or repeated selections cannot capture or send again.");

    session.Update(global);
    await Command("pending-id-list", null, asker, "截图");
    Require((await Command("pending-by-explicit-id", null, asker, "选择会话 session-b")).Contains("已选择 乙会话") &&
        ModuleMessaging.Captures.Count == captures, "An independent explicit session selection cancels the previous screenshot continuation.");
    session.Update(global);
    await Command("pending-name-list", null, asker, "截图");
    Require((await Command("pending-by-explicit-name", null, asker, "选择会话 甲会话")).Contains("已选择 甲会话") &&
        ModuleMessaging.Captures.Count == captures, "Selecting a name also leaves the earlier screenshot unexecuted.");

    session.Update(global);
    await Command("pending-cancel-list", null, asker, "截图");
    Require((await Command("pending-cancel", null, asker, "取消")).Contains("已取消"), "The user can cancel a pending screenshot.");
    await Post("pending-after-cancel", null, asker, "1");
    await Command("pending-cancel-drain", null, asker, "我的ID");
    Require(!apiFixture.Replies.Any(item => item.MessageId == "pending-after-cancel") && ModuleMessaging.Captures.Count == captures,
        "Cancel consumes the pending screenshot before a later number.");

    await Command("pending-replace-list", null, asker, "截图");
    await Command("pending-replace-by-choose", null, asker, "选择会话");
    Require((await Command("pending-plain-choice", null, asker, "1")).Contains("已选择") && ModuleMessaging.Captures.Count == captures,
        "Starting a plain selection overrides the pending screenshot.");
    session.Update(global);
    await Command("pending-interrupt-list", null, asker, "截图");
    await Command("pending-interrupt", null, asker, "菜单");
    Require((await Command("pending-interrupted-name", null, asker, "选择会话 session-a")).Contains("已选择") &&
        ModuleMessaging.Captures.Count == captures, "An intervening command prevents an explicit target from resuming a screenshot.");

    session.Update(global);
    await Command("pending-timeout-list", null, asker, "截图");
    Interlocked.Add(ref choiceClock, 120_000);
    Require((await Command("pending-timeout", null, asker, "1")).Contains("已超时") && ModuleMessaging.Captures.Count == captures,
        "A numeric response at the two-minute deadline does not continue the screenshot.");
    await Command("pending-before-revoke", null, asker, "截图");
    session.Update(global with { PrivateManagers = [peerAsker] });
    Require((await Command("pending-after-revoke", null, asker, "选择会话 session-a")).Contains("设为管理员") &&
        ModuleMessaging.Captures.Count == captures, "Revocation ends pending screenshot selection and blocks the target.");

    session.Update(global);
    await Command("pending-identity-list", null, asker, "截图");
    ModuleMessaging.FirstUser = "replacement-user";
    var changed = await Command("pending-other-user", null, asker, "1");
    Require(changed.Contains("截图请求已取消") && ModuleMessaging.Captures.Count == captures,
        "An explicit ID from a screenshot prompt cannot capture a replacement Windows user.");
    ModuleMessaging.FirstUser = "user-a";
    session.Update(global);
    await Command("pending-capture-error-list", null, asker, "截图");
    ModuleMessaging.AfterCapture = () => throw new InvalidOperationException("Fixture capture receipt lost.");
    Require((await Command("pending-capture-error", null, asker, "1")).Contains("未能从目标会话取得画面") &&
        ModuleMessaging.Captures.Count == ++captures, "An uncertain capture surfaces an error without an automatic retry.");
    await Post("pending-error-retry-number", null, asker, "1");
    await Command("pending-error-drain", null, asker, "我的ID");
    Require(!apiFixture.Replies.Any(item => item.MessageId == "pending-error-retry-number") && ModuleMessaging.Captures.Count == captures,
        "An uncertain capture consumes its continuation instead of running twice.");
    Require(await Command("pending-error-keeps-target", null, asker, "状态") == "甲会话 · 在线" &&
        ModuleMessaging.Captures.Count == captures, "A failed capture leaves the authorized selection available without retrying.");

    session.Update(global);
    await Command("pending-after-capture-list", null, asker, "截图");
    ModuleMessaging.AfterCapture = () => ModuleMessaging.FirstUser = "replacement-before-send";
    Require((await Command("pending-after-capture-identity-check", null, asker, "1")).Contains("未发送截图") &&
        apiFixture.Replies.Single(item => item.MessageId == "pending-after-capture-identity-check").MessageType == 0 &&
        ModuleMessaging.Captures.Count == ++captures, "A change after capture is checked again before media is sent.");
    ModuleMessaging.FirstUser = "user-a";

    session.Update(global);
    Require((await Command("pending-status-list", null, asker, "状态")).Contains("选定后会直接回复状态") &&
        await Command("pending-status-choice", null, asker, "1") == "甲会话 · 在线" &&
        ModuleMessaging.Captures.Count == captures, "Status continuation responds with live status and has no capture side effect.");
    session.Update(global);
    await Command("pending-explicit-start-list", null, asker, "启动RDP");
    Require((await Command("pending-explicit-start-choice", null, asker, "1")).Contains("已选择") &&
        ModuleMessaging.Calls.Count == actions, "Selecting a numbered startup target cannot implicitly run a state-changing operation.");

    async Task ExpectPicture(string id, string choice, string expectedTarget, int count)
    {
        Require(await Command(id, null, asker, choice) == "fixture-image" &&
            apiFixture.Replies.Single(item => item.MessageId == id).MessageType == 7 &&
            ModuleMessaging.Captures.Count == count && ModuleMessaging.Captures.Last() == expectedTarget,
            "The only reply for a valid choice is a single image anchored to the choosing message ID.");
    }
}

async Task CheckPendingChoiceViaGatewayAsync(BotConfig first, string sender)
{
    const string secondApp = "22222222";
    using var secondApi = new QqApiFixture(secondApp, servesGateway: true) { SupportsPrivateKeyboard = true };
    using var secondHttp = new HttpClient(secondApi, disposeHandler: false);
    var second = new BotSession(first with { AppId = secondApp, Port = 0 }, token, secondHttp, () => { });
    var dispatcher = typeof(BotSession).GetMethod("DispatchAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
        .CreateDelegate<Func<string, string, string, CancellationToken, Task>>(second);
    var interaction = typeof(BotSession).GetMethod("DispatchInteractionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
        .CreateDelegate<Func<string, string, string, CancellationToken, Task>>(second);
    var gateway = new QqTransport(secondApp, secret, 0, dispatcher, _ => { }, secondHttp, onInteraction: interaction);
    typeof(BotSession).GetField("_transport", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(second, gateway);
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    using var client = new TcpClient();
    await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, token);
    using var peer = await listener.AcceptTcpClientAsync(token);
    using var socket = WebSocket.CreateFromStream(client.GetStream(), isServer: false, subProtocol: null, keepAliveInterval: Timeout.InfiniteTimeSpan);
    using var remote = WebSocket.CreateFromStream(peer.GetStream(), isServer: true, subProtocol: null, keepAliveInterval: Timeout.InfiniteTimeSpan);
    int captures = ModuleMessaging.Captures.Count;
    try
    {
        gateway.Start(receiveGateway: true, connectGateway: (_, _) => Task.FromResult(socket));
        await Frame(new { op = 10, d = new { heartbeat_interval = 60000 } });
        await Frame(new { op = 0, t = "READY", s = 1, d = new { session_id = "fixture-choice-gateway" } });
        await Event(2, "other-bot-number", "1");
        await Event(3, "other-bot-drain", "我的ID");
        await WaitForReply("other-bot-drain");
        Require(ModuleMessaging.Captures.Count == captures && !secondApi.Replies.Any(item => item.MessageId == "other-bot-number"),
            "The same QQ sender in a separate app does not inherit the first app's pending selection.");
        await Event(4, "gateway-pending-list", "截图");
        await WaitForReply("gateway-pending-list");
        var oldChoice = FirstButton("gateway-pending-list");
        await Event(5, "gateway-manual-fallback", "会话列表");
        await WaitForReply("gateway-manual-fallback");
        Require(secondApi.Replies.Single(item => item.MessageId == "gateway-manual-fallback") is { MessageType: 0, Content: var fallback }
            && fallback.Contains("1. 甲会话 · 在线") && fallback.Contains("回复截图") && !fallback.Contains("session-"),
            "A client that cannot display buttons can ask for a numbered list without losing the pending screenshot.");
        await Event(6, "gateway-fresh-list", "截图");
        await WaitForReply("gateway-fresh-list");
        var freshChoice = FirstButton("gateway-fresh-list");
        var current = secondApi.Replies.Single(item => item.MessageId == "gateway-fresh-list");
        Require(current.Labels is ["甲会话 · 在线", "乙会话 · 离线", "未授权会话 · 离线", "主会话 · 在线"] &&
            current.Content.Contains("直接回复截图") && !current.Content.Contains("甲会话") && !current.Content.Contains("session-"),
            "Four session buttons fit one rich private page and the body does not repeat the names or expose IDs.");
        await Click(7, "gateway-old-button", oldChoice);
        await WaitForReply("gateway-old-button");
        Require(secondApi.Replies.Single(item => item.MessageId == "gateway-old-button") is { IsEvent: true, Content: var expired }
            && expired.Contains("失效")
            && ModuleMessaging.Captures.Count == captures, "An old message button cannot select a new offer.");
        await Click(8, "gateway-wrong-scene", freshChoice, actor: sender, group: true);
        await Click(9, "gateway-other-sender", freshChoice, actor: "pending-choice-peer");
        await WaitForReply("gateway-other-sender");
        Require(secondApi.Replies.Single(item => item.MessageId == "gateway-other-sender").Content.Contains("失效") &&
            !secondApi.InteractionAcks.Contains("gateway-wrong-scene") && ModuleMessaging.Captures.Count == captures,
            "A callback for a different sender or a group cannot consume the private selection.");
        await Event(10, "gateway-choosing-message", freshChoice);
        await WaitForReply("gateway-choosing-message");
        Require(current.AutoSendButtons &&
            secondApi.Replies.Single(item => item.MessageId == "gateway-choosing-message") is { MessageType: 7, Content: "fixture-image", IsEvent: false } &&
            ModuleMessaging.Captures.Count == captures + 1 && ModuleMessaging.Captures.Last() == "session-a",
            "The ordinary private message sent by the session button continues the original screenshot request.");
        await Event(11, "gateway-choosing-message", freshChoice);
        await Event(12, "gateway-drain", "我的ID");
        await WaitForReply("gateway-drain");
        Require(secondApi.Replies.Count(reply => reply.MessageId == "gateway-choosing-message") == 1 && ModuleMessaging.Captures.Count == captures + 1,
            "A replayed button message cannot capture or send again.");
        ModuleMessaging.FirstUser = "common-prefix-alice";
        ModuleMessaging.SecondOverride = new("session-b", "甲会话", "common-prefix-bob", true);
        try
        {
            await Event(13, "gateway-duplicate-names", "选择会话");
            await WaitForReply("gateway-duplicate-names");
            Require(secondApi.Replies.Single(item => item.MessageId == "gateway-duplicate-names").Labels is [var firstLabel, var secondLabel, ..]
                && firstLabel.StartsWith("1. 甲会话") && secondLabel.StartsWith("2. 甲会话"),
                "When the available labels still collide after shortening aliases, only those labels gain position numbers.");
        }
        finally { ModuleMessaging.FirstUser = "user-a"; ModuleMessaging.SecondOverride = null; }
        int runs = ModuleMessaging.ActionsRun.Count;
        await Event(14, "gateway-action-session", "动作列表");
        await WaitForReply("gateway-action-session");
        Require(secondApi.Replies.Single(item => item.MessageId == "gateway-action-session").AutoSendButtons,
            "The session picker can send its selection as an ordinary private message.");
        await Event(15, "gateway-action-page", FirstButton("gateway-action-session"));
        await WaitForReply("gateway-action-page");
        var actionCard = secondApi.Replies.Single(item => item.MessageId == "gateway-action-page");
        Require(actionCard.Labels is ["单会话", "跨会话", "截图测试", "第四项", "第五项", "第六项", "第七项", "第八项", "下一页"] &&
            actionCard.AutoSendButtons && !actionCard.Content.Contains("session-a"), "Actions use named buttons without showing internal IDs.");
        await Event(16, "gateway-action-next", actionCard.Buttons![8]);
        await WaitForReply("gateway-action-next");
        Require(secondApi.Replies.Single(item => item.MessageId == "gateway-action-next").Labels is ["第九项", "下一页"],
            "The next page offers only its own actions.");
        await Event(17, "gateway-action-stale", actionCard.Buttons[0]);
        await WaitForReply("gateway-action-stale");
        Require(secondApi.Replies.Single(item => item.MessageId == "gateway-action-stale").Content.Contains("失效") &&
            ModuleMessaging.ActionsRun.Count == runs, "An old action page cannot run a new selection.");
        await Event(18, "gateway-action-run", FirstButton("gateway-action-next"));
        await WaitForReply("gateway-action-run");
        Require(secondApi.Replies.Single(item => item.MessageId == "gateway-action-run").Content == "已记录动作 ninth" &&
            ModuleMessaging.ActionsRun.Count == runs + 1, "Clicking a named action executes exactly the offered action.");
    }
    finally
    {
        await gateway.StopAsync();
        await second.StopAsync();
    }

    string FirstButton(string id) => secondApi.Replies.Single(item => item.MessageId == id).Buttons![0];

    Task Event(int seq, string id, string content) => Frame(new
    {
        op = 0, t = "C2C_MESSAGE_CREATE", s = seq, id = $"different-envelope-{seq}",
        d = new { id, content, author = new { user_openid = sender } }
    });
    Task Click(int seq, string id, string value, string? actor = null, bool group = false) => Frame(new
    {
        op = 0, t = "INTERACTION_CREATE", s = seq, id = $"different-interaction-envelope-{seq}",
        d = new { id, type = 11, scene = group ? "group" : "c2c", chat_type = group ? 1 : 2,
            user_openid = actor ?? sender, data = new { type = 11, resolved = new { button_id = "1", button_data = value } } }
    });
    Task Frame(object payload) => remote.SendAsync(JsonSerializer.SerializeToUtf8Bytes(payload).AsMemory(),
        WebSocketMessageType.Text, true, token).AsTask();
    async Task WaitForReply(string id)
    {
        while (!secondApi.Replies.Any(item => item.MessageId == id)) await Task.Delay(15, token);
    }
}

async Task CheckRdpReceiptsAsync()
{
    const string owner = "rdp-receipts-owner";
    session.Update(configuration with
    {
        Scope = new("session-a", "user-a"),
        WebhookEnabled = true,
        PrivateManagers = [owner],
        Notifications = [..configuration.Bindings, new(new(QqDestinationKind.Personal, owner), "")],
    });
    int operations = ModuleMessaging.Calls.Count, captures = ModuleMessaging.Captures.Count;

    ModuleMessaging.NextRdpResult = (_, _) => (true, "会话「甲会话」的 RDP 画面已连接。");
    Require((await Command("rdp-start-image", null, owner, "启动本会话")).Contains("已连接"),
        "A successful RDP connection produces its own text receipt.");
    await WaitFor(() => Replies("rdp-start-image").Length == 2);
    Require(Replies("rdp-start-image") is [{ MessageType: 0, Sequence: 1 }, { MessageType: 7, Sequence: 2, Content: "fixture-image" }] &&
        ModuleMessaging.Captures.Count == ++captures && ModuleMessaging.Captures.Last() == "session-a" &&
        ModuleMessaging.Calls.Last() == ("session-a", true) && ModuleMessaging.Calls.Count == ++operations,
        "Only the verified target provides an image; text and image use distinct sequences on the initiating message.");

    await Command("rdp-start-text-rejected", null, owner, "启动RDP");
    await WaitFor(() => Replies("rdp-start-text-rejected").Length == 2);
    Require(Replies("rdp-start-text-rejected") is [{ MessageType: 0, Sequence: 1 }, { MessageType: 7, Sequence: 2 }] &&
        ModuleMessaging.Calls.Count == ++operations && ModuleMessaging.Captures.Count == ++captures &&
        LogBus.Diagnostics.Any(line => line.Contains("QQ RDP 回执发送失败")),
        "A rejected text receipt neither misreports nor repeats the successful RDP action; its independently authorized image still sends.");

    ModuleMessaging.NextRdpResult = (_, _) => (false, "RDP 连接超时，请检查目标是否在线。");
    Require((await Command("rdp-start-failed", null, owner, "启动RDP")).Contains("连接超时") && ModuleMessaging.Calls.Count == ++operations &&
        ModuleMessaging.Captures.Count == captures && Replies("rdp-start-failed").Length == 1,
        "A failed RDP connection sends an accurate receipt and no automatic screenshot.");

    ModuleMessaging.AfterCapture = () => throw new InvalidOperationException("fixture frame unavailable");
    Require((await Command("rdp-start-image-failed", null, owner, "启动RDP")).Contains("启动"), "A successful start gets an initial text receipt.");
    await WaitFor(() => Replies("rdp-start-image-failed").Length == 2);
    Require(Replies("rdp-start-image-failed") is [{ MessageType: 0, Sequence: 1 }, { MessageType: 0, Sequence: 3 } failed] &&
        failed.Content.Contains("RDP 已启动，首张截图未送达") && ModuleMessaging.Calls.Count == ++operations && ModuleMessaging.Captures.Count == ++captures,
        "A capture failure gets an independent receipt, without resending the RDP request or media.");

    await Command("rdp-new-login-prompt", null, owner, "注销本会话");
    ModuleMessaging.LoginGeneration++;
    Require((await Command("rdp-new-login-confirm", null, owner, "确认注销")).Contains("目标 Windows 会话已变化") &&
        ModuleMessaging.Calls.Count == operations, "A different Windows login cannot inherit an earlier QQ logout confirmation.");

    await Command("rdp-expiration-prompt", null, owner, "注销本会话");
    Interlocked.Add(ref choiceClock, 60_000);
    Require((await Command("rdp-expiration-confirm", null, owner, "确认注销")).Contains("已超时") && ModuleMessaging.Calls.Count == operations,
        "A plain-text confirmation still expires after sixty seconds.");

    await Command("rdp-accepted-only-prompt", null, owner, "注销本会话");
    ModuleMessaging.NextRdpResult = (_, _) => (false, "Windows 已接受注销请求，会话尚未确认退出。");
    Require((await Command("rdp-accepted-only-confirm", null, owner, "确认注销")).Contains("尚未确认退出") &&
        (await Command("rdp-repeated-after-unknown", null, owner, "确认注销")).Contains("没有等待确认") && ModuleMessaging.Calls.Count == ++operations,
        "Acceptance without observed completion is reported as unconfirmed and never retried via the consumed confirmation.");
    await Command("rdp-confirmed-prompt", null, owner, "注销本会话");
    ModuleMessaging.NextRdpResult = (_, _) => (true, "会话「甲会话」已注销。");
    Require(await Command("rdp-confirmed-private", null, owner, "确认注销") == "会话「甲会话」已注销。" &&
        ModuleMessaging.Calls.Count == ++operations && ModuleMessaging.Captures.Count == captures,
        "A successful logout receipt is forwarded only after the host confirms completion and never takes a screenshot.");

    QqApiFixture.Reply[] Replies(string id) => apiFixture.Replies.Where(reply => reply.MessageId == id).ToArray();
}

async Task CheckRdpRestartAsync()
{
    const string owner = "rdp-restart-owner", peer = "rdp-restart-peer";
    var restartConfig = configuration with
    {
        Scope = new("session-a", "user-a"), WebhookEnabled = true, GroupCommandsEnabled = true,
        PrivateManagers = [owner, peer], GroupManagers = [new(group, owner), new(group, peer)],
        Notifications = [..configuration.Bindings, new(new(QqDestinationKind.Personal, owner), ""),
            new(new(QqDestinationKind.Personal, peer), "")],
    };
    session.Update(restartConfig);
    int operations = ModuleMessaging.Calls.Count, images = ModuleMessaging.Captures.Count;
    Require((await Command("rdp-restart-prompt", null, owner, "重启本会话")).Contains("确认原会话退出后将重新登录")
        && ModuleMessaging.Calls.Count == operations, "A one-session restart explains both stages and does not log off without approval.");
    Require((await Command("rdp-restart-peer", null, peer, "确认重启")).Contains("没有等待确认")
        && (await Command("rdp-restart-from-group", group, owner, "确认重启")).Contains("没有等待确认")
        && (await Command("rdp-restart-wrong-action", null, owner, "确认注销")).Contains("没有等待确认")
        && ModuleMessaging.Calls.Count == operations, "A restart challenge cannot cross senders, group/private chats or confirmation actions.");
    Require((await Command("rdp-restart-confirm", null, owner, "确认重启")).Contains("已重启"),
        "One confirmation restarts the pinned private target.");
    await WaitFor(() => apiFixture.Replies.Count(reply => reply.MessageId == "rdp-restart-confirm") == 2);
    Require(ModuleMessaging.Calls.Skip(operations).SequenceEqual([("session-a", false), ("session-a", true)])
        && ModuleMessaging.Captures.Count == images + 1 && ModuleMessaging.Captures.Last() == "session-a"
        && (await Command("rdp-restart-repeat", null, owner, "确认重启")).Contains("没有等待确认"),
        "Actual completion triggers only one authorized screenshot of the restarted account; repeated clicks do not repeat either stage.");
    operations += 2;
    images++;

    session.Update(restartConfig with { Scope = null });
    Require((await Command("rdp-restart-global", null, owner, "重启 RDP")).Contains("请选择要重启的 RDP 会话")
        && (await Command("rdp-restart-choice", null, owner, "1")).Contains("重启「甲会话」")
        && ModuleMessaging.Calls.Count == operations,
        "Selecting a global restart target goes directly to its one confirmation without repeating the restart command.");
    ModuleMessaging.NextRdpResult = (_, _) => (false, "会话尚未确认退出。");
    Require((await Command("rdp-restart-stuck", null, owner, "确认重启")).Contains("注销阶段")
        && ModuleMessaging.Calls.Count == ++operations && ModuleMessaging.Captures.Count == images,
        "Unverified logout reports the failed stage and does not open a new login or capture an image.");
    await Command("rdp-restart-cancel-prompt", null, owner, "重启RDP session-a");
    Require((await Command("rdp-restart-cancelled", null, owner, "取消重启")).Contains("已取消")
        && (await Command("rdp-restart-after-cancel", null, owner, "确认重启")).Contains("没有等待确认"),
        "A canceled restart cannot be confirmed subsequently.");
    await Command("rdp-restart-expiry-prompt", group, owner, "重启RDP session-a");
    Interlocked.Add(ref choiceClock, 60_000);
    Require((await Command("rdp-restart-expired", group, owner, "确认重启")).Contains("已超时") && ModuleMessaging.Calls.Count == operations,
        "A group confirmation expires before any action.");

    var controller = new QqRdpCommands();
    var target = ModuleMessaging.Targets().Single(t => t.Id == "session-a");
    var actor = new QqCommandOwner(null, owner);
    Task<QqRdpCommands.Reply> Restart(string command, string arg) => controller.ExecuteAsync(actor, command, arg,
        [target], _ => true, ModuleMessaging.GetRdpLogoffStamp, ModuleMessaging.SetRdpResultAsync, token,
        getRestartStamp: ModuleMessaging.GetRdpRestartStamp, restartRdp: ModuleMessaging.RestartRdpResultAsync);
    var earlier = await Restart("重启RDP", target.Id);
    earlier.PromptDelivered!();
    var later = await Restart("重启RDP", target.Id);
    later.PromptDelivered!();
    Require((await Restart("确认重启", earlier.ConfirmButton!.Split(' ')[1])).Text.Contains("已失效")
        && ModuleMessaging.Calls.Count == operations, "An old rich confirmation cannot consume the newer restart prompt.");
    ModuleMessaging.LoginGeneration++;
    Require((await Restart("确认重启", later.ConfirmButton!.Split(' ')[1])).Text.Contains("Windows 会话已变化")
        && ModuleMessaging.Calls.Count == operations, "The valid confirmation cannot restart a different Windows login.");

    session.Update(restartConfig with { PrivateManagers = [], Grants = [new(owner, "session-a", "user-a", BotPermission.Rdp)] });
    await Command("rdp-restart-without-image-prompt", null, owner, "重启RDP");
    Require((await Command("rdp-restart-without-image-result", null, owner, "确认重启")).Contains("未授权在本私聊发送截图")
        && ModuleMessaging.Calls.Count == operations + 2 && ModuleMessaging.Captures.Count == images,
        "RDP restart permission does not grant private screenshot permission.");
    operations += 2;
    await Command("rdp-restart-group-prompt", group, owner, "重启本会话");
    Require((await Command("rdp-restart-group-peer", group, peer, "确认重启")).Contains("没有等待确认") &&
        (await Command("rdp-restart-group-confirm", group, owner, "确认重启")).Contains("已重启")
        && ModuleMessaging.Calls.Count == operations + 2 && ModuleMessaging.Captures.Count == images,
        "The originating group member can confirm but group restart never sends the desktop to the group.");

    session.Update(restartConfig);
    await Command("rdp-restart-changed-picture-prompt", null, owner, "重启RDP");
    ModuleMessaging.AfterCapture = () => ModuleMessaging.LoginGeneration++;
    await Command("rdp-restart-changed-picture", null, owner, "确认重启");
    await WaitFor(() => apiFixture.Replies.Count(reply => reply.MessageId == "rdp-restart-changed-picture") == 2);
    Require(apiFixture.Replies.Where(reply => reply.MessageId == "rdp-restart-changed-picture").ToArray()
        is [{ MessageType: 0 }, { MessageType: 0 } unsent] && unsent.Content.Contains("RDP 已重启，首张截图未送达"),
        "Changing the restarted Windows login before the screenshot is sent yields only a text receipt.");
}

void RequireIdentityReply(string id, string room, string sender)
{
    Require(apiFixture.Replies.Where(item => item.MessageId == id).ToArray() is [var reply] &&
        reply.IsGroup && reply.Destination == room && reply.MessageType == 0 &&
        reply.Content == "你的本群机器人用户标识（成员 OpenID）\n" + sender,
        $"An unbound group query must reply exactly once in the source group, using d.id and the asking member's OpenID ({id}).");
}

async Task<string> Command(string id, string? room, string sender, string command, string? eventType = null, object? mentions = null)
{
    await Post(id, room, sender, command, eventType, mentions);
    await WaitFor(() => apiFixture.Replies.Any(item => item.MessageId == id));
    var reply = apiFixture.Replies.First(item => item.MessageId == id);
    Require(reply.Destination == (room ?? sender), "Send the reply to the source conversation and original message.");
    return reply.Content;
}

async Task WaitFor(Func<bool> ready)
{
    while (!ready()) await Task.Delay(15, token);
}

async Task Post(string id, string? room, string sender, string command, string? eventType = null, object? mentions = null)
{
    string type = eventType ?? (room == null ? "C2C_MESSAGE_CREATE" : "GROUP_AT_MESSAGE_CREATE");
    var body = JsonSerializer.SerializeToUtf8Bytes(new
    {
        op = 0,
        id = $"envelope-{type}-{id}",
        t = type,
        d = new
        {
            id,
            content = command,
            group_openid = room,
            author = room == null ? (object)new { user_openid = sender } : new { member_openid = sender },
            message_type = 0,
            mentions,
            message_scene = new { ext = new[] { eventType == "GROUP_MESSAGE_CREATE" ? "msg_idx=2" : "msg_idx=1" } }
        }
    });
    string time = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
    byte[] input = [.. Encoding.UTF8.GetBytes(time), .. body];
    byte[] seed = Enumerable.Range(0, Ed25519PrivateKeyParameters.KeySize).Select(i => (byte)secret[i % secret.Length]).ToArray();
    var signer = new Ed25519Signer();
    signer.Init(true, new Ed25519PrivateKeyParameters(seed, 0));
    signer.BlockUpdate(input, 0, input.Length);
    using var request = new HttpRequestMessage(HttpMethod.Post, QqTransport.CallbackPath) { Content = new ByteArrayContent(body) };
    request.Headers.Add("X-Bot-Appid", app);
    request.Headers.Add("X-Signature-Timestamp", time);
    request.Headers.Add("X-Signature-Ed25519", Convert.ToHexStringLower(signer.GenerateSignature()));
    using var response = await inbound.SendAsync(request, token);
    using var ack = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
    Require(response.IsSuccessStatusCode && ack.RootElement.GetProperty("op").GetInt32() == 12, "QQ callback is acknowledged.");
}

static void Require(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
}

internal sealed class QqApiFixture(string app, bool servesGateway = false) : HttpMessageHandler
{
    internal sealed record Reply(string Destination, string? MessageId, string Content, bool IsGroup, int MessageType, int? Sequence,
        string[]? Buttons = null, string[]? Labels = null, bool IsEvent = false, bool AutoSendButtons = false);
    internal readonly ConcurrentQueue<Reply> Replies = new();
    internal readonly ConcurrentQueue<string> InteractionAcks = new();
    internal bool SupportsPrivateKeyboard { get; init; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (servesGateway && request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/gateway")
            return Result(new { url = "wss://api.bot.qq.com/fixture" });
        if (request.RequestUri is not { Scheme: "https", Host: "api.bot.qq.com" } uri)
            throw new InvalidOperationException("Unexpected QQ test request.");
        if (servesGateway && request.Method == HttpMethod.Put && uri.Segments is ["/", "interactions/", var eventId])
        {
            using var ack = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
            if (ack.RootElement.GetProperty("code").GetInt32() != 0) throw new InvalidOperationException("Unexpected interaction ACK.");
            InteractionAcks.Enqueue(eventId);
            return new(HttpStatusCode.NoContent);
        }
        if (request.Method != HttpMethod.Post) throw new InvalidOperationException("Unexpected QQ test request method.");
        if (uri.AbsolutePath == "/app/getAppAccessToken")
            return Result(new { access_token = "qq-session-token", expires_in = 3600 });
        if (uri.Segments is not ["/", "v2/", ("groups/" or "users/") and var recipientType, var destination, var endpoint] ||
            request.Headers.Authorization?.ToString() != "QQBot qq-session-token" ||
            request.Headers.GetValues("X-Union-Appid").Single() != app)
            throw new InvalidOperationException("Unexpected QQ destination.");
        if (endpoint == "files") return Result(new { file_info = "fixture-image" });
        if (endpoint != "messages") throw new InvalidOperationException("Unexpected QQ endpoint.");
        using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
        var payload = body.RootElement;
        var msgType = payload.GetProperty("msg_type").GetInt32();
        if (msgType == 2 && !SupportsPrivateKeyboard &&
            !(recipientType == "groups/" && payload.TryGetProperty("msg_id", out var richId) &&
                richId.GetString() is "group-menu-card" or "group-tools-menu-card" or "group-selection-card"
                    or "group-overview-picture" or "group-groups-page-one" or "group-groups-page-two"))
            return new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { code = 40034090 }) };
        var buttons = msgType == 2 ? payload.GetProperty("keyboard").GetProperty("content").GetProperty("rows").EnumerateArray()
            .SelectMany(row => row.GetProperty("buttons").EnumerateArray()).ToArray() : null;
        var commands = buttons?.Select(button => button.GetProperty("action").GetProperty("data").GetString()!).ToArray();
        var labels = buttons?.Select(button => button.GetProperty("render_data").GetProperty("label").GetString()!).ToArray();
        bool autoSend = buttons is { Length: > 0 } && buttons.Select(button => button.GetProperty("action")).All(action =>
            action.GetProperty("type").GetInt32() == 2 && action.TryGetProperty("enter", out var enter) && enter.GetBoolean());
        bool isEvent = payload.TryGetProperty("event_id", out var eventReference);
        Replies.Enqueue(new(destination.TrimEnd('/'), payload.TryGetProperty("msg_id", out var id) ? id.GetString() : isEvent ? eventReference.GetString() : null,
            msgType == 2 ? payload.GetProperty("markdown").GetProperty("content").GetString()!
                : msgType == 7 ? payload.GetProperty("media").GetProperty("file_info").GetString()! : payload.GetProperty("content").GetString()!,
            recipientType == "groups/", msgType,
            payload.TryGetProperty("msg_seq", out var seq) ? seq.GetInt32() : null, commands, labels, isEvent, autoSend));
        if (id.ValueKind == JsonValueKind.String && id.GetString() == "lookup-rejected")
            return new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { code = 304103 }) };
        if (id.ValueKind == JsonValueKind.String && id.GetString() is "private-lookup-rejected" or "private-help-rejected" or "group-help-rejected")
            return new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { err_code = 304103 }) };
        if (id.ValueKind == JsonValueKind.String && id.GetString() == "rdp-start-text-rejected" && payload.GetProperty("msg_type").GetInt32() == 0)
            return new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { err_code = 304103 }) };
        return Result(new { id = "fixture-reply" });
    }

    private static HttpResponseMessage Result(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
}

namespace SoulLink.Core
{
    internal static class SecretBox
    {
        internal static string Unprotect(string fixture) => fixture;
    }
}

namespace SoulLink.Services
{
    internal static class LogBus
    {
        internal static readonly ConcurrentQueue<string> Diagnostics = new();
        internal static void Info(string text) => Diagnostics.Enqueue(text);
        internal static void Warn(string text, string detail = "") =>
            Diagnostics.Enqueue(detail.Length == 0 ? text : text + " · " + detail);
    }

    internal sealed record MessagingTarget(string Id, string Name, string User, bool Online)
    {
        public string RdpTargetStamp { get; init; } = "fixture-target";
    }
    internal sealed record MessagingAction(string Id, string Name, string[] Targets);
    internal sealed record MessagingOverview(string[] Groups);

    internal static class QuickActionPlan
    {
        internal const string PrimaryId = "primary";
    }

    internal static class ModuleMessaging
    {
        internal static readonly ConcurrentQueue<(string Id, bool WithDiary)> OverviewRequests = new();
        internal static Task<MessagingOverview?> ReadOverviewAsync(MessagingTarget target, bool includeDiary,
            Func<bool> allowed, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!allowed()) throw new InvalidOperationException("Unapproved fixture overview.");
            OverviewRequests.Enqueue((target.Id, includeDiary));
            return Task.FromResult<MessagingOverview?>(new(new string[16]));
        }
        internal static readonly ConcurrentQueue<(string Id, bool Start)> Calls = new();
        internal static readonly ConcurrentQueue<string> ActionsRun = new();
        internal static readonly ConcurrentQueue<string> Captures = new();
        internal static string FirstUser = "user-a";
        internal static volatile MessagingTarget? SecondOverride;
        internal static volatile MessagingTarget? AdditionalTarget;
        internal static Action? BeforeRdpAuthorization;
        internal static Action? AfterCapture;
        internal static Func<string, bool, (bool Completed, string Message)>? NextRdpResult;
        internal static int LoginGeneration;
        internal static MessagingTarget[] Targets() =>
        [
            new("session-a", "甲会话", FirstUser, true),
            SecondOverride ?? new("session-b", "乙会话", "user-b", false),
            new("session-c", "未授权会话", "user-c", false),
            new(QuickActionPlan.PrimaryId, "主会话", "master-user", true),
            ..(AdditionalTarget is { } extra ? new[] { extra } : Array.Empty<MessagingTarget>()),
        ];
        public static MessagingTarget[] ScreenshotTargets() => Targets();
        public static Task<byte[]> CaptureWhenReadyAsync(string id, Func<bool> allowed, CancellationToken ct) => CaptureAsync(id, allowed, ct);
        public static string? GetRdpLogoffStamp(string id) => Targets().Any(target => target.Id == id) ? $"{id}-{LoginGeneration}" : null;
        public static string? GetRdpRestartStamp(string id) => GetRdpLogoffStamp(id);
        public static async Task<(bool Completed, string Message)> RestartRdpResultAsync(string id, Func<bool> allowed,
            CancellationToken ct, string expectedLogoffStamp)
        {
            var logoff = await SetRdpResultAsync(id, false, allowed, ct, expectedLogoffStamp);
            if (!logoff.Completed) return (false, "重启在注销阶段未完成。" + logoff.Message);
            if (!allowed()) return (false, "原 RDP 会话已注销，授权已变更。");
            var login = await SetRdpResultAsync(id, true, allowed, ct, null);
            if (login.Completed) LoginGeneration++;
            return login.Completed ? (true, "会话已重启。") : (false, "原会话已注销，重新登录失败。" + login.Message);
        }
        internal static async Task<string> SetRdpAsync(string id, bool start, Func<bool> allowed, CancellationToken ct)
            => (await SetRdpResultAsync(id, start, allowed, ct, start ? null : GetRdpLogoffStamp(id))).Message;
        public static Task<(bool Completed, string Message)> SetRdpResultAsync(string id, bool start, Func<bool> allowed,
            CancellationToken ct, string? expectedLogoffStamp)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Exchange(ref BeforeRdpAuthorization, null)?.Invoke();
            if (!allowed()) throw new InvalidOperationException("The fake target did not receive current authorization.");
            if (!start && expectedLogoffStamp != GetRdpLogoffStamp(id))
                return Task.FromResult((false, "目标 Windows 会话已变化，请重新发送「注销RDP」。"));
            Calls.Enqueue((id, start));
            var next = Interlocked.Exchange(ref NextRdpResult, null);
            return Task.FromResult(next?.Invoke(id, start) ?? (true, "已记录" + (start ? "启动 " : "注销 ") + id));
        }
        internal static MessagingAction[] Actions() =>
        [new("single", "单会话", ["session-a"]), new("mixed", "跨会话", ["session-a", "session-b"]),
            new("photo", "截图测试", ["session-a"]), new("fourth", "第四项", ["session-a"]), new("fifth", "第五项", ["session-a"]),
            new("sixth", "第六项", ["session-a"]), new("seventh", "第七项", ["session-a"]), new("eighth", "第八项", ["session-a"]),
            new("ninth", "第九项", ["session-a"])];
        internal static Task<string> RunAsync(string id, Func<string, bool> allowed, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!Actions().Single(action => action.Id == id).Targets.All(allowed)) throw new InvalidOperationException("Unapproved fixture action.");
            ActionsRun.Enqueue(id);
            return Task.FromResult(id == "photo" ? "已执行 · 截图测试" : "已记录动作 " + id);
        }
        internal static Task<byte[]> CaptureAsync(string id, Func<bool> allowed, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!allowed()) throw new InvalidOperationException("Unapproved fixture screenshot.");
            Captures.Enqueue(id);
            Interlocked.Exchange(ref AfterCapture, null)?.Invoke();
            return Task.FromResult<byte[]>([255, 216, 255, 217]);
        }
    }
}

namespace SoulLink.Plugins.QqBot
{
    internal static class QqOverviewCard
    {
        internal const int GroupsPerPage = 12;
        internal static Task<byte[]> RenderAsync(MessagingOverview data, bool groups, int page, CancellationToken ct) =>
            Task.FromResult<byte[]>([255, 216, 255, 217]);
    }
}
