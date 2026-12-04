using System.Collections.Concurrent;
using System.Collections;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using SoulLink;
using SoulLink.Models;
using SoulLink.Plugins.QqBot;
using SoulLink.Services;

internal static class QqBotViewCheck
{
    private const string AppId = "12345678";
    private const string FixtureSecret = "test-fixture-key";
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [STAThread]
    private static void Main()
    {
        var app = new Application();
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/SoulLink;component/Theme/Styles.xaml"),
        });
        var account = new Account { Id = "fixture-session", UserName = "FixtureUser", DisplayName = "测试会话" };
        App.Config.Accounts = [account];
        App.Config.Settings.RemoteControlAccountIds = [account.Id];
        App.Config.Settings.OnlyAutomationAccounts = true;
        ThemeManager.Apply();

        string configPath = Path.GetTempFileName();
        string blockedPath = configPath + ".blocked";
        using var mock = new MenuApi(configPath);
        using var http = new HttpClient(mock);
        var plugin = new QqBotPlugin();
        Field(plugin, "_path").SetValue(plugin, configPath);
        Field(plugin, "_http").SetValue(plugin, http);
        Field(plugin, "_stop").SetValue(plugin, new CancellationTokenSource());

        FrameworkElement view = plugin.CreateLobbyView();
        plugin.SetLobbyViewActive(view, true);
        var window = new Window
        {
            Width = 1040, Height = 700, Content = new Border { Padding = new Thickness(210, 48, 32, 0), Child = view },
            Left = SystemParameters.VirtualScreenLeft - 1200, Top = SystemParameters.VirtualScreenTop,
            WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false, ShowInTaskbar = false,
        };
        window.Show();
        try
        {
            Pump();
            CheckColumns(window, view);

            var scope = Labeled<ComboBox>(view, "管理范围");
            var choices = scope.Items.Cast<object>().Select(choice =>
                (string)choice.GetType().GetProperty(scope.DisplayMemberPath)!.GetValue(choice)!).ToArray();
            Require(choices.SequenceEqual(["全局管理", "测试会话"]) &&
                Find<TextBlock>(view).Any(label => label.Text.Contains("包括以后新增的账号", StringComparison.Ordinal)),
                "The same form uses one scope picker with the global entry and session names.");
            var advanced = (Expander)Field(view, "_commandsExpander").GetValue(view)!;
            advanced.IsExpanded = true;
            Pump();
            Require(Find<ComboBox>(view).Count(box => box.IsVisible) == 1,
                "There are no other session selectors in the old authorization settings.");
            advanced.IsExpanded = false;

            var appId = Labeled<TextBox>(view, "AppID");
            var portInput = (TextBox)Field(view, "_port").GetValue(view)!;
            Require(portInput.Text == "", "New bots default to QQ Gateway without a local callback port.");
            appId.Text = AppId;
            Labeled<PasswordBox>(view, "AppSecret（密钥）").Password = FixtureSecret;
            var manual = (Expander)Field(view, "_manualOpenIds").GetValue(view)!;
            Require(!manual.IsExpanded, "Manual receiver IDs are optional and initially folded.");
            manual.IsExpanded = true;
            Pump();
            Labeled<TextBox>(view, "私聊 OpenID（选填）").Text = "direct-user";
            Labeled<TextBox>(view, "群 OpenID（选填）").Text = "direct-group";
            var port = ReservePort();
            portInput.Text = port.ToString();
            scope.SelectedIndex = 1;
            Click(view, "保存设置");
            JsonNode Saved() => JsonNode.Parse(File.ReadAllText(configPath))!.AsArray().Single()!;
            string[] PrivateManagers() => Saved()["PrivateManagers"]?.AsArray().Select(item => (string)item!).ToArray() ?? [];
            bool IsGroupManager(string group, string member) => Saved()["GroupManagers"]?.AsArray().Any(item =>
                (string?)item?["GroupOpenId"] == group && (string?)item?["MemberOpenId"] == member) == true;
            WaitFor(() => mock.HasCurrentSession && mock.Commands.Contains("重启本会话"), "Direct save publishes the session menu and its restart shortcut.");
            var directScope = Saved()["Scope"]!.DeepClone();
            Require((string?)directScope["TargetId"] == account.Id && appId.IsReadOnly,
                "Direct save stores the selected session and keeps the same form in edit mode.");
            Require(PrivateManagers().SequenceEqual(["direct-user"]) &&
                !IsGroupManager("direct-group", "fixture-member") && Saved()["GroupManagers"]?.AsArray().Count is null or 0,
                "A new hand-entered private recipient becomes a manager; a hand-entered group has no inferred manager.");

            scope.SelectedIndex = 0;
            var groupCommands = (CheckBox)Field(view, "_groupWebhook").GetValue(view)!;
            groupCommands.IsChecked = false;
            Click(view, "保存设置");
            WaitFor(() => mock.HasSessionPicker && mock.Commands.Contains("重启RDP"), "Changing to global adds a direct native selector and the global restart shortcut.");
            Require(Saved()["Scope"] == null && (bool?)Saved()["GroupCommandsEnabled"] == false,
                "Global save honors the disabled group instruction setting.");

            PostBinding(port, "fixture callback readiness probe", "callback-ready");
            string GenerateBinding()
            {
                Click(view, "生成绑定 ID");
                string code = "";
                WaitFor(() =>
                {
                    code = Find<TextBox>(view).FirstOrDefault(item => item.IsVisible &&
                        AutomationProperties.GetLabeledBy(item) is TextBlock { Text: "发给机器人的绑定 ID" })?.Text ?? "";
                    return code.StartsWith("SL-", StringComparison.Ordinal);
                }, "Generate an ID from the existing bot.");
                return code;
            }
            bool HasStatus(string text) => Find<TextBlock>(view).Any(label => label.IsVisible && label.Text.Contains(text));
            bool GatewayIsOffline() => HasStatus("QQ 网关离线") || HasStatus("QQ 网关已停止接收");
            const string ignoredGroupId = "未处理 QQ 群聊 ID 请求";
            void SelectRecipient(string id)
            {
                var list = Labeled<ListBox>(view, "已绑定的接收方");
                list.SelectedItem = list.Items.Cast<ListBoxItem>().Single(item => AutomationProperties.GetHelpText(item) == id);
                Pump();
            }

            WaitFor(GatewayIsOffline, "The WebSocket failure remains visible while a signed legacy callback still works.");
            PostBinding(port, "我的ID", "ignored-group-id", "unbound-group");
            WaitFor(() => HasStatus(ignoredGroupId), "The earlier group ID request failed on the saved disabled setting.");
            CheckPinnedStatus(window, view);
            scope.SelectedIndex = 1;
            groupCommands.IsChecked = true;
            string privateCode = GenerateBinding();
            PostBinding(port, privateCode, "private-bind");
            WaitFor(() => mock.HasCurrentSession && mock.Commands.Contains("重启本会话"), "Verified binding publishes the currently chosen session menu.");
            WaitFor(() => mock.Replies.Count == 1, "Private verified binding replies.");
            var bound = Saved();
            var recipients = bound["Notifications"]!.AsArray().Select(entry => (string?)entry!["Recipient"]!["OpenId"]);
            Require(JsonNode.DeepEquals(directScope, bound["Scope"]) &&
                recipients.ToHashSet().SetEquals(["direct-user", "direct-group", "paired-user"]) &&
                PrivateManagers().ToHashSet().SetEquals(["direct-user", "paired-user"]),
                "Private binding keeps existing recipients and applies the current scope and its manager in the same save.");
            Require(mock.Replies.Single() == new MenuApi.ReplyRecord("/v2/users/paired-user/messages", "private-bind",
                "SoulLink 已绑定当前对话。", true), "Private confirmation replies only after the target reaches disk.");
            Require(HasStatus("已绑定 QQ 私聊") && !HasStatus(ignoredGroupId) &&
                HasStatus("正在发送 QQ 绑定回复") && !plugin.TrySuspendForUpdate(),
                "Saving the verified binding clears the obsolete operation error and hot swap waits for the pending reply.");
            PostBinding(port, privateCode, "private-bind");
            mock.CompletePrivateReply.TrySetResult();
            WaitFor(() => HasStatus("QQ 绑定回复已发送"), "The successful QQ reply is reported separately.");
            Require(mock.Replies.Count == 1 && GatewayIsOffline(),
                "A duplicated signed event does not cause a second reply, and reply success does not hide the offline gateway.");

            Directory.CreateDirectory(blockedPath);
            Field(plugin, "_path").SetValue(plugin, blockedPath);
            string groupCode = GenerateBinding();
            PostBinding(port, groupCode, "group-bind", "paired-group");
            WaitFor(() => HasStatus("保存绑定失败"), "The group match stays available after a failed file replacement.");
            Require(mock.Replies.Count == 1 && Saved()["Notifications"]!.AsArray().Count == 3 &&
                !IsGroupManager("paired-group", "fixture-member"),
                "A failed disk write does not send a QQ reply, add a recipient or grant its sender rights.");
            Field(plugin, "_path").SetValue(plugin, configPath);
            Click(view, "重试保存绑定");
            WaitFor(() => HasStatus("QQ 绑定回复已发送"), "Retrying the saved match replies to the original group message.");
            Require(mock.Replies.Last() == new MenuApi.ReplyRecord("/v2/groups/paired-group/messages", "group-bind",
                "SoulLink 已保存本群绑定。发送绑定码的成员已设为管理员。", true), "The successful group confirmation reports the saved group and initial manager.");
            Require(IsGroupManager("paired-group", "fixture-member") && !IsGroupManager("direct-group", "fixture-member"),
                "Retry saves the original group sender as a manager of that group alone.");

            string rejectedReplyCode = GenerateBinding();
            PostBinding(port, rejectedReplyCode, "rejected-reply", "another-group");
            WaitFor(() => HasStatus("QQ 回复未确认"), "The platform failure is reported independently.");
            Require(HasStatus("已绑定 QQ群") && mock.Replies.Count == 3 && mock.Replies.Last().SavedBeforeReply &&
                Saved()["Notifications"]!.AsArray().Count == 5 && Saved()["Grants"]!.AsArray().Count == 0 &&
                Saved()["GroupRdpGrants"]!.AsArray().Count == 0,
                "A rejected reply cannot undo persisted group administration, resend or add legacy rights.");

            SelectRecipient("direct-user");
            Click(view, "移除管理员身份");
            Require(!PrivateManagers().Contains("direct-user"), "Removing an existing private administrator takes effect in one click.");
            manual.IsExpanded = true;
            Pump();
            Labeled<TextBox>(view, "私聊 OpenID（选填）").Text = "direct-user";
            Click(view, "保存设置");
            Require(!PrivateManagers().Contains("direct-user"), "Retyping an existing notification recipient does not grant administration.");

            SeedLegacyGrant(plugin, account);
            Click(view, "新增机器人");
            var robots = Labeled<ListBox>(view, "已保存的机器人");
            robots.SelectedIndex = 0;
            Pump();
            SelectRecipient("direct-user");
            Require(HasStatus("有旧版授权"), "The old session grant is disclosed without converting it to administrator.");
            var nickname = Labeled<TextBox>(view, "机器人昵称（可选）");
            nickname.Text = "isolated-draft";
            Click(view, "设为管理员");
            Require(!PrivateManagers().Contains("direct-user") && (string?)Saved()["Nickname"] != "isolated-draft" &&
                HasStatus("一并生效"), "An explicit administrator action leaves unrelated drafts unsaved.");
            Click(view, "取消更改");
            Require(nickname.Text == "" && !PrivateManagers().Contains("direct-user"), "Cancel discards both draft changes.");
            Click(view, "设为管理员");
            Require(PrivateManagers().Contains("direct-user") && Saved()["Grants"]!.AsArray().Count == 1,
                "A clean recipient can become administrator in one click without expanding or deleting its old session grant.");
            Click(view, "移除管理员身份");
            Require(!PrivateManagers().Contains("direct-user") && HasStatus("仍有旧版会话授权"),
                "Removing the administrator role discloses the surviving legacy session grant.");
            advanced.IsExpanded = true;
            Pump();
            var legacy = Find<Expander>(view).Single(item => Equals(item.Header, "旧版会话授权"));
            legacy.IsExpanded = true;
            Pump();
            Labeled<ListBox>(view, "旧版授权").SelectedIndex = 0;
            Click(view, "撤销选中旧授权");
            Require(Saved()["Grants"]!.AsArray().Count == 0, "Legacy authorization is revocable without a second scope picker.");
            advanced.IsExpanded = false;

            SelectRecipient("direct-group");
            Require(HasStatus("请该成员在本群") && HasStatus("此群尚无管理员"),
                "A previously bound group with no manager shows the code-based migration path.");
            var memberInput = Find<Expander>(view).Single(item => Equals(item.Header, "手动添加群成员 OpenID"));
            memberInput.IsExpanded = true;
            Pump();
            Labeled<TextBox>(view, "群成员 OpenID").Text = "manual-member";
            Click(view, "添加群管理员");
            Require(IsGroupManager("direct-group", "manual-member"), "An existing group can gain a manager through its member OpenID.");
            var anotherMemberCode = GenerateBinding();
            PostBinding(port, anotherMemberCode, "group-additional", "direct-group");
            WaitFor(() => HasStatus("QQ 绑定回复已发送"), "The existing group can be paired again to add a different sender.");
            Require(IsGroupManager("direct-group", "manual-member") && IsGroupManager("direct-group", "fixture-member"),
                "Pairing an existing group preserves the other administrators.");
            var managers = Labeled<ListBox>(view, "此群的管理员");
            managers.SelectedItem = managers.Items.Cast<ListBoxItem>()
                .Single(item => AutomationProperties.GetHelpText(item) == "manual-member");
            Click(view, "移除选中管理员");
            Require(!IsGroupManager("direct-group", "manual-member") && IsGroupManager("direct-group", "fixture-member") &&
                IsGroupManager("paired-group", "fixture-member"), "Removing one group manager leaves the other group members and groups intact.");

            PostBinding(port, "我的ID", "identity-rejected");
            WaitFor(() => HasStatus("QQ 私聊 ID 回复失败"), "An actual QQ rejection is shown as the recent operation.");
            PostBinding(port, "我的ID", "identity-delivered");
            WaitFor(() => HasStatus("QQ 私聊 ID 回复已发送"), "A successful ID query becomes the recent operation.");
            Require(!HasStatus("QQ 私聊 ID 回复失败") && GatewayIsOffline() && HasStatus("已收到验签通过"),
                "ID success clears the obsolete error while both independent receive statuses remain visible.");
            CheckPinnedStatus(window, view);
            window.Width = 770;
            Pump();
            var guide = Find<ScrollViewer>(view).Single(scroll => AutomationProperties.GetName(scroll) == "QQ 配置说明");
            Require(!guide.IsVisible, "The narrow view keeps its existing guide switch.");
            CheckPinnedStatus(window, view);

            var newAccount = new Account { Id = "later-session", UserName = "FixtureLater", DisplayName = "后来新增的会话" };
            App.Config.Accounts = [account, newAccount];
            App.Config.Settings.RemoteControlAccountIds = [account.Id, newAccount.Id];
            scope.SelectedIndex = 0;
            Click(view, "保存设置");
            Require(Saved()["Scope"] == null && scope.Items.Count == 3 &&
                PrivateManagers().Contains("paired-user") && IsGroupManager("paired-group", "fixture-member"),
                "Global scope includes a newly available session without selecting it separately or reassigning administrators.");

            Click(view, "新增机器人");
            Require(ReferenceEquals(appId, Labeled<TextBox>(view, "AppID")) && !appId.IsReadOnly && appId.Text == "",
                "Adding a bot reuses the existing form with empty credentials.");
            CheckRestoredMenu(window, configPath);
            Console.WriteLine("QQ WPF layout, administrators, binding replies, and automatic/retry menu lifecycle passed.");
        }
        finally
        {
            plugin.SetLobbyViewActive(view, false);
            try
            {
                var stop = plugin.StopAsync();
                WaitFor(() => stop.IsCompleted, "The fixture module stops.");
                stop.GetAwaiter().GetResult();
            }
            finally
            {
                File.Delete(configPath);
                if (Directory.Exists(blockedPath)) Directory.Delete(blockedPath);
                app.Shutdown();
            }
        }
    }

    private static void CheckRestoredMenu(Window window, string configPath)
    {
        using var api = new MenuApi(configPath);
        api.SeedExistingExternalMenu();
        api.RejectOneMenuRead();
        using var http = new HttpClient(api);
        var plugin = new QqBotPlugin();
        Field(plugin, "_stop").SetValue(plugin, new CancellationTokenSource());
        Field(plugin, "_http").SetValue(plugin, http);
        Field(plugin, "_path").SetValue(plugin, configPath);
        var configType = plugin.GetType().Assembly.GetType("SoulLink.Plugins.QqBot.BotConfig", true)!;
        var config = JsonNode.Parse(File.ReadAllText(configPath))!.AsArray().Single()!.DeepClone();
        config["Port"] = 0; // The primary fixture still owns its separate legacy callback port.
        plugin.GetType().GetMethod("Attach", PrivateInstance)!.Invoke(plugin,
            [config.Deserialize(configType)]);
        var shell = (Border)window.Content;
        var original = shell.Child;
        FrameworkElement? menuView = null;
        try
        {
            WaitFor(() => api.MenuReads == 1, "Startup checks the restored bot without ever opening a view.");
            FrameworkElement OpenFreshView()
            {
                // Request while the last view is still attached to guarantee a new instance.
                var fresh = plugin.CreateLobbyView();
                if (menuView != null) plugin.SetLobbyViewActive(menuView, false);
                shell.Child = menuView = fresh;
                plugin.SetLobbyViewActive(fresh, true);
                Pump();
                return fresh;
            }
            bool HasStatus(string text) => menuView != null && Find<TextBlock>(menuView)
                .Any(label => label.IsVisible && label.Text.Contains(text, StringComparison.Ordinal));
            OpenFreshView();
            WaitFor(() => HasStatus("QQ 私聊菜单未同步"), "The startup failure is visible above the settings.");
            OpenFreshView();
            Require(HasStatus("QQ 私聊菜单未同步") && api.MenuReads == 1,
                "A new view retains the failure without retrying automatically on open.");
            Click(menuView!, "重试同步");
            WaitFor(() => HasStatus("QQ 平台已确认私聊菜单"), "Manual retry reconciles the missing native menu.");
            Require(api.MenuWrites == 1 && api.ExternalMenuIsPreserved && api.HasSessionPicker,
                "Retry used the saved global scope and preserved the existing external menu.");

            int completedReads = api.MenuReads;
            OpenFreshView();
            Require(HasStatus("QQ 平台已确认私聊菜单") && api.MenuReads == completedReads,
                "A reopened view retains the confirmed result without a second check.");
            Click(menuView!, "检查私聊菜单");
            WaitFor(() => api.MenuReads > completedReads && HasStatus("QQ 平台已确认私聊菜单"),
                "The user can recheck the menu without replacing it.");
            Require(api.MenuWrites == 1, "Rechecking a matching menu is idempotent.");

            var publish = api.HoldNextMenuWrite();
            var scope = Labeled<ComboBox>(menuView!, "管理范围");
            scope.SelectedIndex = 1;
            Click(menuView!, "保存设置");
            WaitFor(() => publish.Started.Task.IsCompleted, "Pause the first scope write inside the QQ fixture.");
            scope.SelectedIndex = 0;
            Click(menuView!, "保存设置");
            publish.Release.TrySetResult();
            WaitFor(() => api.MenuWrites == 3 && api.HasSessionPicker && HasStatus("QQ 平台已确认私聊菜单"),
                "A newer saved scope is reconciled after the last in-flight request.");
            Require(api.ExternalMenuIsPreserved, "Scope changes cannot overwrite the owner's unrelated menu.");
        }
        finally
        {
            if (menuView != null) plugin.SetLobbyViewActive(menuView, false);
            shell.Child = original;
            var stop = plugin.StopAsync();
            WaitFor(() => stop.IsCompleted, "Stop the restored menu fixture.");
            stop.GetAwaiter().GetResult();
        }
    }

    private static void CheckColumns(Window window, FrameworkElement view)
    {
        var scrolls = Find<ScrollViewer>(view).ToArray();
        var settings = scrolls.SingleOrDefault(scroll => AutomationProperties.GetName(scroll) == "QQ 机器人设置")
            ?? throw new InvalidOperationException("The settings scroll region is missing.");
        var guide = scrolls.SingleOrDefault(scroll => AutomationProperties.GetName(scroll) == "QQ 配置说明")
            ?? throw new InvalidOperationException("The guide scroll region is missing.");
        Rect Bounds(FrameworkElement element) => element.TransformToAncestor(window).TransformBounds(new Rect(element.RenderSize));
        Rect left = Bounds(settings), right = Bounds(guide), save = Bounds(Button(view, "保存设置"));
        double proportion = left.Width / (left.Width + right.Width);
        Require(settings.IsVisible && guide.IsVisible && proportion is > 0.60 and < 0.67 &&
            left.Right < right.Left && save.Right <= left.Right, "The guide is beside the wider settings and Save stays on the left.");
        double guideTop = Bounds(guide).Top;
        settings.ScrollToEnd();
        Pump();
        Require(settings.VerticalOffset > 0 && guide.VerticalOffset == 0 && Bounds(guide).Top == guideTop &&
            Bounds(Button(view, "保存设置")) == save, "The settings scroll independently of the guide and footer.");
        settings.ScrollToTop();
        Pump();
    }

    private static void SeedLegacyGrant(QqBotPlugin plugin, Account account)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var sessions = (IEnumerable)plugin.GetType().GetProperty("Bots", instance)!.GetValue(plugin)!;
        var session = sessions.Cast<object>().Single();
        var config = session.GetType().GetProperty("Config", instance)!.GetValue(session)!;
        object? Read(string property) => config.GetType().GetProperty(property, instance)!.GetValue(config);
        var grantType = config.GetType().Assembly.GetType("SoulLink.Plugins.QqBot.Grant", true)!;
        var permissionType = config.GetType().Assembly.GetType("SoulLink.Plugins.QqBot.BotPermission", true)!;
        var legacy = Array.CreateInstance(grantType, 1);
        var grant = Activator.CreateInstance(grantType, instance, null,
            ["direct-user", account.Id, account.UserName, Enum.Parse(permissionType, "Screenshot")], null);
        legacy.SetValue(grant, 0);
        var save = (Task)plugin.GetType().GetMethod("SaveAsync", instance)!.Invoke(plugin,
            [AppId, "", Read("Port"), true, legacy, Read("Bindings"), Read("GroupCommandsEnabled"),
                Read("GroupGrants"), config, Read("Nickname"), Read("Scope"), Read("PrivateManagers"), Read("GroupManagers")])!;
        WaitFor(() => save.IsCompleted, "Seed a legacy per-session permission under the existing bot.");
        save.GetAwaiter().GetResult();
    }

    private static void CheckPinnedStatus(Window window, FrameworkElement view)
    {
        var status = (Border)Field(view, "_statusCard").GetValue(view)!;
        var settings = Find<ScrollViewer>(view).Single(scroll => AutomationProperties.GetName(scroll) == "QQ 机器人设置");
        Rect Bounds(FrameworkElement element) => element.TransformToAncestor(window).TransformBounds(new Rect(element.RenderSize));
        Rect initial = Bounds(status), save = Bounds(Button(view, "保存设置"));
        Require(status.IsVisible && initial.Bottom <= Bounds(settings).Top,
            "The complete status block lies above the scrolling settings in the left column.");

        settings.ScrollToTop();
        Pump();
        settings.ScrollToVerticalOffset(45);
        Pump();
        Require(settings.VerticalOffset > 0 && Bounds(status) == initial && Bounds(Button(view, "保存设置")) == save,
            "Scrolling the credentials keeps the status and fixed action footer stationary.");
    }

    private static void PostBinding(int port, string code, string id, string? group = null)
    {
        object message = group == null
            ? new { op = 0, t = "C2C_MESSAGE_CREATE", d = new { id, content = code, author = new { user_openid = "paired-user" } } }
            : new { op = 0, t = "GROUP_AT_MESSAGE_CREATE",
                d = new { id, group_openid = group, content = "<@fixture-bot> " + code, author = new { member_openid = "fixture-member" } } };
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(message);
        string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        byte[] signed = [.. Encoding.ASCII.GetBytes(timestamp), .. body];
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(Encoding.ASCII.GetBytes(FixtureSecret + FixtureSecret), 0));
        signer.BlockUpdate(signed, 0, signed.Length);
        using var local = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/qqbot/")
        {
            Content = new ByteArrayContent(body),
        };
        request.Headers.Add("X-Bot-Appid", AppId);
        request.Headers.Add("X-Signature-Timestamp", timestamp);
        request.Headers.Add("X-Signature-Ed25519", Convert.ToHexStringLower(signer.GenerateSignature()));
        using var response = local.Send(request);
        Require(response.IsSuccessStatusCode, "The signed loopback event is accepted.");
    }

    private static int ReservePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static T Labeled<T>(DependencyObject root, string text) where T : Control => Find<T>(root).Single(
        item => AutomationProperties.GetLabeledBy(item) is TextBlock label && label.Text == text);
    private static Button Button(DependencyObject root, string text) =>
        Find<Button>(root).Single(button => Equals(button.Content, text));
    private static FieldInfo Field(object owner, string name) => owner.GetType().GetField(name, PrivateInstance)!;

    private static void Click(DependencyObject root, string text)
    {
        var button = Button(root, text);
        button.BringIntoView();
        Pump();
        Require(button.IsVisible && button.IsEnabled, $"The {text} button is operable.");
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
        Pump();
    }

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Find<T>(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    private static void WaitFor(Func<bool> ready, string message)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!ready() && stopwatch.Elapsed < TimeSpan.FromSeconds(8))
        {
            Pump();
            Thread.Sleep(10);
        }
        Require(ready(), message);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class MenuApi(string configPath) : HttpMessageHandler
    {
        internal sealed record ReplyRecord(string Path, string Id, string Content, bool SavedBeforeReply);
        internal sealed class PendingWrite
        {
            internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly object _menuLock = new();
        private JsonObject? _menu;
        private PendingWrite? _holdWrite;
        private int _version, _menuReads, _menuWrites, _rejectNextRead;
        internal int MenuReads => Volatile.Read(ref _menuReads);
        internal int MenuWrites => Volatile.Read(ref _menuWrites);
        internal bool ExternalMenuIsPreserved
        {
            get { lock (_menuLock) return (string?)_menu?["items"]?[0]?["name"] == "外部菜单"; }
        }
        internal bool HasSessionPicker
        {
            get
            {
                lock (_menuLock)
                {
                    var picker = _menu?["items"]?.AsArray().SingleOrDefault(item => (string?)item?["name"] == "选会话");
                    return (string?)picker?["type"] == "send_message" && (string?)picker?["send_message"] == "选择会话";
                }
            }
        }
        internal bool HasCurrentSession
        {
            get
            {
                lock (_menuLock) return _menu?["items"]?.AsArray().Any(item => (string?)item?["name"] == "当前会话" &&
                    (string?)item?["send_message"] == "当前会话") == true;
            }
        }

        internal volatile string[] Commands = [];
        internal readonly ConcurrentQueue<ReplyRecord> Replies = new();
        internal readonly TaskCompletionSource CompletePrivateReply = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            // Handle every outbound request locally. An unavailable gateway forces the signed loopback callback.
            return (request.Method.Method, request.RequestUri!.AbsolutePath) switch
            {
                ("POST", "/app/getAppAccessToken") => Reply(new { access_token = "fixture-token", expires_in = 3600 }),
                ("GET", "/gateway") => Reply(new { code = 1 }, HttpStatusCode.Forbidden),
                ("GET", "/v2/menu") => ReadMenu(request),
                ("PUT", "/v2/menu") => await PublishAsync(request, ct),
                ("GET", "/v2/panels") => Reply(new { records = Array.Empty<object>(), is_end = true }),
                ("POST", "/v2/panels") => Reply(new { panel_id = "fixture-panel" }),
                ("POST", var path) when path.EndsWith("/messages", StringComparison.Ordinal) =>
                    await ConfirmBindingAsync(path, request.Content!, ct),
                _ => throw new InvalidOperationException("Unexpected QQ request in the fixture."),
            };
        }

        private async Task<HttpResponseMessage> ConfirmBindingAsync(string path, HttpContent content, CancellationToken ct)
        {
            string recipient = path.Split('/')[^2];
            var body = JsonNode.Parse(await content.ReadAsStringAsync(ct))!;
            string id = (string)body["msg_id"]!;
            if (id == "identity-rejected") return Reply(new { code = 40030020 }, HttpStatusCode.Forbidden);
            if (id == "identity-delivered") return Reply(new { id = "fixture-id-reply" });
            bool persisted = JsonNode.Parse(File.ReadAllText(configPath))!.AsArray().Single()!["Notifications"]!
                .AsArray().Any(binding => (string?)binding!["Recipient"]!["OpenId"] == recipient);
            Replies.Enqueue(new(path, id, (string)body["content"]!, persisted));
            Require((int?)body["msg_type"] == 0 && (int?)body["msg_seq"] is > 0, "Confirmation uses a passive text reply.");
            if (id == "private-bind") await CompletePrivateReply.Task.WaitAsync(ct);
            return id == "rejected-reply"
                ? Reply(new { code = 40030020 }, HttpStatusCode.Forbidden)
                : Reply(new { id = "fixture-message" });
        }

        internal void SeedExistingExternalMenu()
        {
            lock (_menuLock)
            {
                _menu = JsonNode.Parse("""{"items":[{"name":"外部菜单","type":"link","link":"https://example.invalid"}]}""")!.AsObject();
                _version = 1;
            }
        }

        internal void RejectOneMenuRead() => Interlocked.Exchange(ref _rejectNextRead, 1);
        internal PendingWrite HoldNextMenuWrite()
        {
            var write = new PendingWrite();
            Interlocked.Exchange(ref _holdWrite, write);
            return write;
        }

        private HttpResponseMessage ReadMenu(HttpRequestMessage request)
        {
            Require(request.Headers.GetValues("X-Union-Appid").Single() == AppId, "Only the configured app menu is read.");
            Interlocked.Increment(ref _menuReads);
            if (Interlocked.Exchange(ref _rejectNextRead, 0) == 1)
                return Reply(new { code = 40030020 }, HttpStatusCode.Forbidden);
            lock (_menuLock) return Reply(new { version = _version, menu = _menu?.DeepClone() });
        }

        private async Task<HttpResponseMessage> PublishAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Require(request.Headers.GetValues("X-Union-Appid").Single() == AppId, "Only the configured app menu is written.");
            var menu = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!["menu"]!.AsObject();
            var owned = menu["items"]!.AsArray().Single(item => (string?)item?["name"] == "⚙SoulLink")!;
            if (Interlocked.Exchange(ref _holdWrite, null) is { } pending)
            {
                pending.Started.TrySetResult();
                await pending.Release.Task.WaitAsync(ct);
            }
            lock (_menuLock)
            {
                _menu = menu;
                Interlocked.Increment(ref _menuWrites);
                Commands = owned["sub_menu_items"]!.AsArray().Select(item => (string)item!["send_message"]!).ToArray();
                return Reply(new { version = ++_version });
            }
        }

        private static HttpResponseMessage Reply(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };
    }
}
