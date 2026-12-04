using System.Windows;
using System.IO;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Net.Http;
using System.Runtime.InteropServices;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.QqBot;

internal sealed class QqBotView : UserControl
{
    private const string GlobalScopeLabel = "全局管理";
    private const double TwoColumnMinimumWidth = 620;
    private readonly QqBotPlugin _plugin;
    private readonly Grid _panel = new() { MaxWidth = 1150, Margin = new Thickness(12, 0, 12, 12) };
    private readonly Grid _settingsColumn = new();
    private readonly ColumnDefinition _settingsWidth = new(), _columnGap = new(), _guideWidth = new();
    private readonly ScrollViewer _guideScroll;
    private readonly StackPanel _editor = new(), _callbackSettings = new();
    private readonly StackPanel _privateAdministration = new(), _groupAdministration = new();
    private readonly Grid _privateMenuRow = new();
    private readonly StackPanel _robotList = new(), _bindingInputs = new(), _recipientList = new();
    private readonly StackPanel _challenge = new() { Visibility = Visibility.Collapsed };
    private readonly StackPanel _credentials;
    private readonly Border _statusCard;
    private readonly Border _footerCard;
    private readonly WrapPanel _robotActions, _bindingActions;
    private readonly WrapPanel _editActions;
    private readonly Expander _botSettingsExpander, _commandsExpander, _filterOptions, _manualOpenIds, _legacyPermissions;
    private readonly TextBlock _settingsHeading = Heading("机器人配置"), _guideHeading = Heading("QQ 配置教程");
    private readonly ListBox _bots = GrantList();
    private readonly ComboBox _scopeTarget = new() { DisplayMemberPath = nameof(ScopeChoice.Label) };
    private readonly TextBox _app=new(), _port=new(), _notificationAccount=new() { MaxLength=128 };
    private readonly TextBox _nickname = new() { MaxLength = 64 };
    private readonly TextBox _privateRecipient = new() { MaxLength = 256 }, _groupRecipient = new() { MaxLength = 256 };
    private readonly TextBox _challengeCode = new() { IsReadOnly = true };
    private readonly PasswordBox _secret=new();
    private readonly CheckBox _webhook=new() { Content="启用 QQ 私聊指令", Margin=new Thickness(0,12,0,4) };
    private readonly CheckBox _groupWebhook=new() { Content="启用 QQ 群聊指令", Margin=new Thickness(0,4,0,4) };
    private readonly TextBox _groupMember=new() { MaxLength=256 };
    private readonly TextBlock _status = StatusText(), _feedback = StatusText(), _bindingFeedback = StatusText();
    private readonly TextBlock _gatewayStatus = StatusText(), _receiverStatus = StatusText();
    private readonly TextBlock _bindingReplyStatus = StatusText();
    private readonly TextBlock _privateMenuStatus = StatusText(), _groupMenuStatus = StatusText();
    private readonly TextBlock _botSettingsLabel = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _scopeNote = Label(""), _copyStatus = StatusText();
    private readonly ListBox _legacyGrants = GrantList(), _bindings = GrantList(), _groupManagers = GrantList();
    private readonly TextBlock _privateAdminNote = StatusText(), _groupAdminNote = StatusText();
    private readonly List<Grant> _draft=[];
    private readonly List<NotificationBinding> _draftBindings=[];
    private readonly List<GroupRdpGrant> _draftGroupGrants=[];
    private readonly HashSet<string> _draftPrivateManagers = new(StringComparer.Ordinal);
    private readonly HashSet<QqGroupSender> _draftGroupManagers = [];
    private readonly Dictionary<string, MenuSynchronization> _menuSync = new(StringComparer.Ordinal);
    private readonly Button _backToSettings;
    private readonly Button _cancelOperation, _cancelBinding, _retryBinding, _copyChallenge, _deleteBot, _testNotification, _removeBinding, _syncShortcutMenu, _syncGroupMenu;
    private readonly Button _togglePrivateManager, _removeGroupManager, _revokeLegacyGrant;
    private CancellationTokenSource? _operation;
    private QqBindingMatch? _verifiedMatch;
    private BotEdit? _verifiedEdit;
    private int _bindingReplyVersion;
    private IInputElement? _previousFocus;
    private BotConfig? _baseline;
    private MessagingTarget[] _availableTargets = [];
    private string? _activeGroup;
    private string _loadedPort = "";
    private bool _showNarrowGuide;
    private bool _loading, _loadingScope, _active, _busy, _bindingOperation, _savingBinding;
    private string? SelectedId => (_bots.SelectedItem as ListBoxItem)?.Tag as string;

    private sealed record ScopeChoice(BotTargetScope? Scope, string Label, bool Available = true);
    private sealed record BotEdit(string AppId, string Secret, int Port, bool PrivateCommands, bool GroupCommands,
        Grant[] Grants, NotificationBinding[] Bindings, GroupRdpGrant[] GroupGrants, BotConfig? Previous,
        string? Nickname, BotTargetScope? Scope, string BindingAccount, string[] PrivateManagers, QqGroupSender[] GroupManagers);

    private sealed class MenuSynchronization
    {
        internal readonly HashSet<QqDestination> Pending = [];
        internal readonly Dictionary<QqDestination, string> GroupStatus = [];
        internal QqDestination? Current;
        internal bool Running;
    }

    internal QqBotView(QqBotPlugin plugin)
    {
        _plugin = plugin;
        SetResourceReference(ForegroundProperty, "TextPrimary");
        SetResourceReference(FontFamilyProperty, "UiFont");
        FontWeight = FontWeights.Normal;
        FontSize = 13;
        _settingsColumn.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _settingsColumn.RowDefinitions.Add(new RowDefinition());
        _settingsColumn.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var state = new StackPanel();
        state.Children.Add(_gatewayStatus);
        state.Children.Add(_receiverStatus);
        state.Children.Add(_status);
        _privateMenuRow.ColumnDefinitions.Add(new ColumnDefinition());
        _privateMenuRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _privateMenuStatus.VerticalAlignment = VerticalAlignment.Center;
        _privateMenuRow.Children.Add(_privateMenuStatus);
        _syncShortcutMenu = Button("检查私聊菜单", (_, _) => RetryShortcutMenu());
        _syncShortcutMenu.Margin = new Thickness(8, 3, 0, 3);
        _syncShortcutMenu.ToolTip = "按已保存的管理范围检查 QQ 私聊输入栏菜单。";
        ToolTipService.SetShowOnDisabled(_syncShortcutMenu, true);
        Grid.SetColumn(_syncShortcutMenu, 1);
        _privateMenuRow.Children.Add(_syncShortcutMenu);
        state.Children.Add(_privateMenuRow);
        _statusCard = Card(state);
        _statusCard.Padding = new Thickness(14, 4, 14, 4);
        _statusCard.Margin = new Thickness(0, 0, 0, 8);
        _statusCard.Visibility = Visibility.Collapsed;
        _settingsColumn.Children.Add(_statusCard);
        var settingsScroll = SettingsScroll(_editor, "QQ 机器人设置");
        Grid.SetRow(settingsScroll, 1);
        _settingsColumn.Children.Add(settingsScroll);
        _backToSettings = Button("返回机器人设置", (_, _) => NavigateGuide(show: false));
        _guideScroll = SettingsScroll(BuildGuide(), "QQ 配置说明");
        Grid.SetColumn(_guideScroll, 2);
        _panel.ColumnDefinitions.Add(_settingsWidth);
        _panel.ColumnDefinitions.Add(_columnGap);
        _panel.ColumnDefinitions.Add(_guideWidth);
        _panel.Children.Add(_settingsColumn);
        _panel.Children.Add(_guideScroll);
        _panel.SizeChanged += (_, args) => ArrangeColumns(args.NewSize.Width);
        ArrangeColumns(0);
        Content = _panel;

        var robots = Section(_editor);
        Field(_robotList, "已保存的机器人", _bots);
        _robotActions = Row(Button("新增机器人", (_, _) => NewBot()),
            Button("查看配置说明", (_, _) => NavigateGuide(show: true)));
        _settingsHeading.Margin = new Thickness(0, 6, 12, 4);
        robots.Children.Add(Row(_settingsHeading, _robotActions));
        robots.Children.Add(_robotList);
        var botSettings = new StackPanel();
        _botSettingsExpander = Expandable(_botSettingsLabel, botSettings);
        _editor.Children.Add(_botSettingsExpander);
        var form = new StackPanel();
        var formCard = Card(form);
        formCard.Margin = new Thickness(0, 0, 0, 10);
        botSettings.Children.Add(formCard);
        var credentials = _credentials = new StackPanel();
        form.Children.Add(credentials);
        credentials.Children.Add(PairedFields("AppID", _app, "AppSecret（密钥）", _secret));
        _secret.ToolTip="编辑已有机器人时，留空可沿用已保存的凭据";
        credentials.Children.Add(PairedFields("机器人昵称（可选）", _nickname, "管理范围", _scopeTarget));
        credentials.Children.Add(_scopeNote);

        var recipients = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        recipients.Children.Add(Heading("绑定 QQ 私聊或群"));
        form.Children.Add(recipients);
        _bindingActions = Row(Button("生成绑定 ID", async (_, _) => await BindAsync(), "PrimaryButton"));
        recipients.Children.Add(_bindingActions);
        recipients.Children.Add(Label("私聊发码后即可管理。在群里，发码的人会成为该群管理员。"));
        recipients.Children.Add(_bindingFeedback);
        recipients.Children.Add(_bindingReplyStatus);
        _copyChallenge = Button("复制绑定 ID", (_, _) => CopyChallenge(), "PrimaryButton");
        _copyChallenge.Visibility = Visibility.Collapsed;
        Field(_challenge, "发给机器人的绑定 ID", _challengeCode);
        _challengeCode.SetResourceReference(FontFamilyProperty, "MonoFont");
        recipients.Children.Add(_challenge);
        _retryBinding = Button("重试保存绑定", async (_, _) => await SaveVerifiedBindingAsync(), "PrimaryButton");
        _retryBinding.Visibility = Visibility.Collapsed;
        _cancelBinding = Button("取消绑定", (_, _) => CancelOperation());
        _cancelBinding.Visibility = Visibility.Collapsed;
        recipients.Children.Add(Row(_copyChallenge, _retryBinding, _cancelBinding));
        recipients.Children.Add(_copyStatus);
        recipients.Children.Add(_bindingInputs);
        var manual = new StackPanel();
        manual.Children.Add(PairedFields("私聊 OpenID（选填）", _privateRecipient, "群 OpenID（选填）", _groupRecipient));
        manual.Children.Add(Label("填写群 OpenID 只绑定群。可在群里发码，或绑定后选中群添加管理员。"));
        _manualOpenIds = Expandable("已有 OpenID？手动填写", manual);
        _bindingInputs.Children.Add(_manualOpenIds);
        var filter = new StackPanel();
        Field(filter, "Windows 用户名", _notificationAccount);
        filter.Children.Add(Label("留空可接收管理范围内的全部订阅通知。填写用户名后，这个私聊或群只接收该账号的通知。"));
        var filterLabel = new TextBlock { Text = "筛选订阅通知（可选）", TextWrapping = TextWrapping.Wrap };
        _filterOptions = Expandable(filterLabel, filter);
        _notificationAccount.TextChanged += (_, _) =>
        {
            var account = _notificationAccount.Text.Trim();
            filterLabel.Text = account.Length == 0 ? "筛选订阅通知（可选）" : $"筛选订阅通知（{account}）";
        };
        _bindingInputs.Children.Add(_filterOptions);
        recipients.Children.Add(_recipientList);
        Field(_recipientList, "已绑定的接收方", _bindings, "暂无接收方");
        _testNotification = Button("发送测试通知", async (_, _) => await TestAsync());
        _removeBinding = Button("移除选中接收方", (_, _) => RemoveBinding());
        _recipientList.Children.Add(Row(_testNotification, _removeBinding));
        _recipientList.Children.Add(_privateAdministration);
        _privateAdministration.Children.Add(_privateAdminNote);
        _togglePrivateManager = Button("设为管理员", async (_, _) => await TogglePrivateManagerAsync(), "DesktopButton");
        _privateAdministration.Children.Add(Row(_togglePrivateManager));

        _recipientList.Children.Add(_groupAdministration);
        _groupAdministration.Children.Add(_groupAdminNote);
        Field(_groupAdministration, "此群的管理员", _groupManagers, "此群尚无管理员");
        _removeGroupManager = Button("移除选中管理员", async (_, _) => await RemoveGroupManagerAsync());
        _groupAdministration.Children.Add(Row(_removeGroupManager));
        _groupAdministration.Children.Add(Label("要添加成员，可用上方「生成绑定 ID」，请该成员在本群 @机器人发送。已有管理员会保留。"));
        var manualMember = new StackPanel();
        Field(manualMember, "群成员 OpenID", _groupMember);
        manualMember.Children.Add(Row(Button("添加群管理员", async (_, _) => await AddGroupManagerAsync())));
        _groupAdministration.Children.Add(Expandable("手动添加群成员 OpenID", manualMember));

        var menus = new StackPanel();
        var menuCard = Card(Expandable("QQ群指令面板 · 同步与重试", menus));
        menuCard.Margin = new Thickness(0, 0, 0, 10);
        botSettings.Children.Add(menuCard);
        _syncGroupMenu = Button("同步选中群的指令面板", (_, _) => QueueSelectedGroupMenu());
        _syncGroupMenu.ToolTip = "在已绑定的接收方中选中一个已保存的群。";
        ToolTipService.SetShowOnDisabled(_syncGroupMenu,true);
        menus.Children.Add(Row(_syncGroupMenu));
        menus.Children.Add(_groupMenuStatus);

        var commands = new StackPanel();
        _commandsExpander = Expandable("高级设置 · 指令与权限", commands);
        botSettings.Children.Add(Card(_commandsExpander));
        commands.Children.Add(_webhook);
        commands.Children.Add(_groupWebhook);
        commands.Children.Add(_callbackSettings);
        Field(_callbackSettings,"Webhook 本机端口（选填）",_port);
        _callbackSettings.Children.Add(Label("使用 WebSocket 时可留空。已在 QQ 开放平台配置 HTTPS 回调的机器人可填写对应的本机端口。"));
        var callbackAddress = Label("");
        _callbackSettings.Children.Add(callbackAddress);
        _port.TextChanged += (_, _) =>
        {
            bool valid = int.TryParse(_port.Text, out int port) && port is >= 1024 and <= 65535;
            callbackAddress.Text = valid ? $"本机回调地址  http://127.0.0.1:{port}/qqbot/" : "";
            callbackAddress.Visibility = valid ? Visibility.Visible : Visibility.Collapsed;
        };
        var legacy = new StackPanel();
        _legacyPermissions = Expandable("旧版会话授权", legacy);
        commands.Children.Add(_legacyPermissions);
        legacy.Children.Add(Label("这些规则仍按原会话和原权限执行。"));
        Field(legacy, "旧版授权", _legacyGrants, "暂无旧版授权");
        _revokeLegacyGrant = Button("撤销选中旧授权", async (_, _) => await RevokeLegacyGrantAsync());
        legacy.Children.Add(Row(_revokeLegacyGrant));

        var footer = new StackPanel();
        _footerCard = Card(footer);
        _footerCard.Margin = new Thickness(0, 8, 0, 0);
        _footerCard.Padding = new Thickness(14, 8, 14, 8);
        Grid.SetRow(_footerCard, 2);
        _settingsColumn.Children.Add(_footerCard);
        footer.Children.Add(_feedback);
        _cancelOperation=Button("取消",(_,_)=>CancelOperation());
        _cancelOperation.Visibility=Visibility.Collapsed;
        footer.Children.Add(Row(_cancelOperation));
        _deleteBot = Button("删除此机器人", async (_, _) => await DeleteAsync());
        _editActions = Row(Button("保存设置", async (_, _) => await SaveAsync(), "PrimaryButton"),
            Button("取消更改", (_, _) => DiscardEdits()), _deleteBot);
        footer.Children.Add(_editActions);
        _webhook.Checked+=(_,_)=>RefreshInteractiveControls();
        _webhook.Unchecked+=(_,_)=>RefreshInteractiveControls();
        _groupWebhook.Checked+=(_,_)=>RefreshInteractiveControls();
        _groupWebhook.Unchecked+=(_,_)=>RefreshInteractiveControls();
        _bots.SelectionChanged += (_, args) =>
        {
            if (_loading) return;
            if (HasUnsavedChanges() && !ThemedMessage.Confirm(Window.GetWindow(this), "切换 QQ 机器人",
                    "当前机器人有未保存的更改。放弃这些更改并切换？"))
            {
                _loading = true;
                try { _bots.SelectedItem = args.RemovedItems.Count == 0 ? null : args.RemovedItems[0]; }
                finally { _loading = false; }
                return;
            }
            LoadBot(SelectedId);
            _botSettingsExpander.IsExpanded = true;
        };
        _scopeTarget.SelectionChanged += (_, _) => RefreshScopeEditor();
        _groupManagers.SelectionChanged += (_, _) => _removeGroupManager.IsEnabled = _groupManagers.SelectedItem != null;
        _legacyGrants.SelectionChanged += (_, _) => _revokeLegacyGrant.IsEnabled = _legacyGrants.SelectedItem != null;
        _bindings.SelectionChanged += (_, _) => RefreshRecipientActions();
        RefreshBots(null);
        _botSettingsExpander.IsExpanded = true;
    }

    private static Border Card(FrameworkElement content) => ModuleSettingsColumns.CreateCard(content);

    private static ScrollViewer SettingsScroll(FrameworkElement content, string name)
    {
        var scroll = new ScrollViewer
        {
            Content = content,
            ClipToBounds = true,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        AutomationProperties.SetName(scroll, name);
        return scroll;
    }

    private void ArrangeColumns(double width)
    {
        bool sideBySide = width >= TwoColumnMinimumWidth;
        _settingsWidth.Width = sideBySide ? new GridLength(64, GridUnitType.Star) :
            _showNarrowGuide ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        _guideWidth.Width = sideBySide ? new GridLength(36, GridUnitType.Star) :
            _showNarrowGuide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        _columnGap.Width = new GridLength(sideBySide ? 14 : 0);
        _settingsColumn.Visibility = sideBySide || !_showNarrowGuide ? Visibility.Visible : Visibility.Collapsed;
        _guideScroll.Visibility = sideBySide || _showNarrowGuide ? Visibility.Visible : Visibility.Collapsed;
        _backToSettings.Visibility = sideBySide ? Visibility.Collapsed : Visibility.Visible;
    }

    private void NavigateGuide(bool show)
    {
        _showNarrowGuide = show && _panel.ActualWidth < TwoColumnMinimumWidth;
        ArrangeColumns(_panel.ActualWidth);
        var heading = show ? _guideHeading : _settingsHeading;
        heading.BringIntoView();
        heading.Focus();
    }

    private static StackPanel Section(Panel parent, TextBlock? title = null)
    {
        var content = new StackPanel();
        if (title != null) content.Children.Add(title);
        var card = Card(content);
        card.Margin = new Thickness(0, 0, 0, 10);
        parent.Children.Add(card);
        return content;
    }

    private static Expander Expandable(object header, FrameworkElement content)
    {
        content.Margin = new Thickness(0, 6, 0, 0);
        var expander = new Expander { Header = header, Content = content, Margin = new Thickness(0, 6, 0, 4) };
        expander.SetResourceReference(StyleProperty, "DesktopExpander");
        expander.SetResourceReference(BackgroundProperty, "ModuleSettingsHeaderSurface");
        return expander;
    }

    private Border BuildGuide()
    {
        _settingsHeading.Focusable = true;
        _guideHeading.Focusable = true;
        KeyboardNavigation.SetIsTabStop(_settingsHeading, false);
        KeyboardNavigation.SetIsTabStop(_guideHeading, false);
        var guide = new StackPanel();
        guide.Children.Add(_guideHeading);
        guide.Children.Add(Row(_backToSettings));
        AddGuideStep(guide, "接入 QQ 机器人",
            "在 QQ 开放平台的「开发设置」复制 AppID 和 AppSecret，填在左侧。接入方式保持默认的 WebSocket，SoulLink 会在生成绑定 ID 或保存设置时连接机器人。");
        AddGuideStep(guide, "选择管理范围",
            "「全局管理」覆盖 SoulLink 中允许远程操作的全部账号，以后新增的也会自动纳入。只管理一个会话时，直接选它的名称。");
        AddGuideStep(guide, "绑定 QQ",
            "点「生成绑定 ID」并复制，在 60 秒内发给机器人。私聊直接发，群里先 @机器人。收到后会自动保存，机器人在原对话回复。已知 OpenID 也可手动填写并保存。");
        AddGuideStep(guide, "查看和调整管理员",
            "新绑定的私聊自动成为管理员。群内发码时，只有实际发送验证码的成员成为管理员。手填群 OpenID 后，可选中该群填写成员 OpenID。已有私聊接收方也可选中后设为管理员。");
        guide.Children.Add(Label("启用对应指令后，绑定前也可查自己的 ID。私聊发「我的ID」可查私聊 OpenID，群里 @机器人发「我的ID」可查自己的群成员 OpenID。查询不会授予管理权限。"));
        AddGuideStep(guide, "打开 QQ 原生菜单",
            "私聊点底部「选会话」查看有权操作的会话。在 QQ 群的机器人设置中，将消息接收设为「仅艾特消息」（仅接收 @ 消息）。在群指令面板点选一项并发送，或手动 @机器人发送指令。群聊的管理权限由 SoulLink 中保存的群管理员和会话授权决定。重启或注销时，在机器人提示后确认。");
        AddGuideStep(guide, "私聊正常，群里只回复菜单",
            "全量群消息模式仅处理「菜单」「帮助」「我的 ID」等公开指令。先检查本群机器人是否开启「仅艾特消息」，再发送一次群指令。");
        AddGuideStep(guide, "私聊没有回复",
            "先看左侧的连接状态和 QQ 开放平台的服务状态。若已连接，仍收不到测试账号的私聊，请核对「服务范围」。开发测试时，可在「开发设置 → 开发体验号码设置」添加用于私聊的 QQ 号。");
        AddGuideStep(guide, "接收订阅通知",
            "给接收方发送测试通知后，可在「消息订阅」启用规则。主动通知需要 QQ 开放平台授予主动消息权限。");
        var card = Card(guide);
        card.VerticalAlignment = VerticalAlignment.Top;
        return card;
    }

    private static void AddGuideStep(Panel guide, string title, string instructions)
    {
        var heading = Label(title);
        heading.FontWeight = FontWeights.SemiBold;
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level3);
        guide.Children.Add(heading);
        guide.Children.Add(Label(instructions));
    }

    private static TextBlock Label(string text)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 4) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        return label;
    }

    private static TextBlock Heading(string text)
    {
        var heading = Label(text);
        heading.SetResourceReference(StyleProperty, "Title");
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        return heading;
    }

    private static TextBlock StatusText()
    {
        var status = Label("");
        status.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        var style = new Style(typeof(TextBlock));
        var empty = new Trigger { Property = TextBlock.TextProperty, Value = "" };
        empty.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        style.Triggers.Add(empty);
        status.Style = style;
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        return status;
    }

    private static Button Button(string text, RoutedEventHandler clicked, string style = "GhostButton")
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 4, 8, 4), Padding = new Thickness(12, 7, 12, 7) };
        button.SetResourceReference(StyleProperty, style);
        button.Click += clicked;
        return button;
    }
    private static WrapPanel Row(params FrameworkElement[] items)
    { var row=new WrapPanel(); foreach(var item in items) row.Children.Add(item); return row; }

    private static Grid PairedFields(string leftLabel, Control left, string rightLabel, Control right)
    {
        var fields = new Grid();
        fields.ColumnDefinitions.Add(new ColumnDefinition());
        fields.ColumnDefinitions.Add(new ColumnDefinition());
        var leftField = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
        var rightField = new StackPanel { Margin = new Thickness(6, 0, 0, 0) };
        Grid.SetColumn(rightField, 1);
        Field(leftField, leftLabel, left);
        Field(rightField, rightLabel, right);
        fields.Children.Add(leftField);
        fields.Children.Add(rightField);
        return fields;
    }

    private static void Field(Panel panel, string text, Control input, string? prompt = null)
    {
        var label = Label(text);
        panel.Children.Add(label);
        AutomationProperties.SetLabeledBy(input, label);
        if (prompt == null)
        {
            panel.Children.Add(input);
            return;
        }

        var placeholder = Label(prompt);
        placeholder.IsHitTestVisible = false;
        placeholder.Margin = new Thickness(12, 0, 30, 0);
        placeholder.VerticalAlignment = VerticalAlignment.Center;
        var placeholderStyle = new Style(typeof(TextBlock));
        placeholderStyle.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        var empty = new DataTrigger
        {
            Binding = new Binding(input is ListBox ? nameof(ItemsControl.HasItems) : nameof(ComboBox.SelectedIndex)) { Source = input },
            Value = input is ListBox ? (object)false : -1
        };
        empty.Setters.Add(new Setter(VisibilityProperty, Visibility.Visible));
        placeholderStyle.Triggers.Add(empty);
        placeholder.Style = placeholderStyle;
        AutomationProperties.SetHelpText(input, prompt);

        var field = new Grid();
        if (input is ListBox)
        {
            var border = new Border { Child = input, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8) };
            border.SetResourceReference(Border.BackgroundProperty, "FieldBackground");
            border.SetResourceReference(Border.BorderBrushProperty, "StrokeSoft");
            field.Children.Add(border);
        }
        else
        {
            field.Children.Add(input);
        }
        field.Children.Add(placeholder);
        panel.Children.Add(field);
    }

    private static ListBox GrantList()
    {
        var list = new ListBox { MinHeight = 52, MaxHeight = 160, Padding = new Thickness(4) };
        list.SetResourceReference(StyleProperty, "GlassListBox");
        list.SetResourceReference(ForegroundProperty, "TextPrimary");
        return list;
    }

    private static ListBoxItem GrantItem(string text, object data)
    {
        var item = new ListBoxItem { Tag = data, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap } };
        AutomationProperties.SetName(item, text);
        return item;
    }
    internal void SetActive(bool active)
    {
        if (_active==active) return;
        _active=active;
        if (active)
        {
            _plugin.Changed+=RefreshStatus;
            RefreshStatus();
        }
        else { _plugin.Changed-=RefreshStatus; CancelOperation(); }
    }
    private void RefreshStatus()
    {
        var bot = _plugin.Bots.FirstOrDefault(item => item.Config.AppId == SelectedId);
        _gatewayStatus.Text = bot?.ConnectionStatus ?? "";
        _receiverStatus.Text = bot?.ReceiverStatus ?? "";
        _status.Text = bot?.Status ?? "";
        RefreshMenuControls();
        _statusCard.Visibility = _gatewayStatus.Text.Length + _receiverStatus.Text.Length + _status.Text.Length > 0 ||
            _privateMenuRow.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
    }
    private void RefreshBots(string? select)
    {
        SelectSavedBot(select);
        LoadBot(SelectedId);
    }

    private void SelectSavedBot(string? select)
    {
        _loading = true;
        try
        {
            _bots.Items.Clear();
            foreach (var bot in _plugin.Bots)
            {
                var config = bot.Config;
                var name = string.IsNullOrEmpty(config.Nickname) ? config.AppId : $"{config.Nickname} · {config.AppId}";
                var item = GrantItem(name, config.AppId);
                _bots.Items.Add(item);
                if (config.AppId == select) _bots.SelectedItem = item;
            }
            if (select == null && _bots.Items.Count > 0) _bots.SelectedIndex = 0;
            _robotList.Visibility = _bots.HasItems ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _loading = false; }
    }

    private void NewBot()
    {
        _botSettingsExpander.IsExpanded = true;
        if (_bots.SelectedIndex != -1) _bots.SelectedIndex = -1;
        _app.Focus();
    }

    private void DiscardEdits()
    {
        if (_busy || !HasUnsavedChanges()) return;
        var selected = SelectedBinding;
        LoadBot(SelectedId);
        RebuildBindings(selected);
        _feedback.Text = "已恢复上次保存的设置。";
    }

    private bool HasUnsavedChanges()
    {
        var saved = _baseline;
        var selectedScope = (_scopeTarget.SelectedItem as ScopeChoice)?.Scope;
        bool scopeChanged = saved?.Scope is not { } original ? selectedScope != null :
            selectedScope == null || !original.Matches(selectedScope.TargetId, selectedScope.TargetUser);
        return _app.Text.Trim() != (saved?.AppId ?? "") || _secret.Password.Length != 0 ||
            _nickname.Text.Trim() != (saved?.Nickname ?? "") || scopeChanged ||
            _port.Text != _loadedPort || _webhook.IsChecked != (saved?.ReceivesCommands ?? true) ||
            _groupWebhook.IsChecked != (saved?.GroupCommandsEnabled ?? true) ||
            _privateRecipient.Text.Trim().Length != 0 || _groupRecipient.Text.Trim().Length != 0 ||
            _notificationAccount.Text.Trim().Length != 0 ||
            !_draft.SequenceEqual(saved?.Grants ?? []) || !_draftBindings.SequenceEqual(saved?.Bindings ?? []) ||
            !_draftGroupGrants.SequenceEqual(saved?.GroupGrants ?? []) ||
            !_draftPrivateManagers.SetEquals(saved?.PrivateManagers ?? []) ||
            !_draftGroupManagers.SetEquals(saved?.GroupManagers ?? []);
    }

    internal void Release()
    {
        SetActive(false);
        _bindingReplyVersion++;
        _verifiedMatch = null;
        _verifiedEdit = null;
        _secret.Clear();
        _challengeCode.Clear();
    }

    private void LoadBot(string? id)
    {
        var bot=_plugin.Bots.FirstOrDefault(b=>b.Config.AppId==id);
        _baseline=bot?.Config;
        _activeGroup = null;
        _deleteBot.Visibility = id == null ? Visibility.Collapsed : Visibility.Visible;
        _deleteBot.IsEnabled = id != null;
        _app.Text=id??""; _app.IsReadOnly=id!=null; _secret.Clear();
        _nickname.Text = bot?.Config.Nickname ?? "";
        _port.Text = bot?.Config.Port is > 0 and var port ? port.ToString() : "";
        _loadedPort = _port.Text;
        _webhook.IsChecked = bot?.Config.ReceivesCommands ?? true;
        _groupWebhook.IsChecked = bot?.Config.GroupCommandsEnabled ?? true;
        RefreshInteractiveControls();
        _groupMember.Clear();
        _draft.Clear(); if (bot!=null) _draft.AddRange(bot.Config.Grants);
        _draftBindings.Clear(); if (bot!=null) _draftBindings.AddRange(bot.Config.Bindings);
        _draftGroupGrants.Clear(); if (bot!=null) _draftGroupGrants.AddRange(bot.Config.GroupGrants);
        _draftPrivateManagers.Clear();
        _draftPrivateManagers.UnionWith(bot?.Config.PrivateManagers ?? []);
        _draftGroupManagers.Clear();
        _draftGroupManagers.UnionWith(bot?.Config.GroupManagers ?? []);
        _notificationAccount.Clear();
        _filterOptions.IsExpanded = false;
        _manualOpenIds.IsExpanded = false;
        _privateRecipient.Clear();
        _groupRecipient.Clear();
        _bindingFeedback.Text = "";
        _bindingReplyVersion++;
        _bindingReplyStatus.Text = "";
        _bindings.SelectedIndex = -1;
        LoadScope();
        RebuildBindings(); RefreshStatus(); _feedback.Text="";
    }

    private void LoadScope()
    {
        _loadingScope = true;
        _availableTargets = ModuleMessaging.Targets();
        var duplicateNames = _availableTargets.GroupBy(target => target.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var scopes = new List<ScopeChoice> { new(null, GlobalScopeLabel) };
        scopes.AddRange(_availableTargets.Select(target => new ScopeChoice(new(target.Id, target.User),
            duplicateNames.Contains(target.Name) || target.Name == GlobalScopeLabel
                ? $"{target.Name}（{target.User} · {target.Id}）"
                : target.Name)));
        var saved = _baseline?.Scope;
        var selected = saved == null ? scopes[0] : scopes.FirstOrDefault(option =>
            option.Scope is { } scope && saved.Matches(scope.TargetId, scope.TargetUser));
        if (selected == null && saved != null)
        {
            selected = new ScopeChoice(saved, $"{saved.TargetId}（会话不可用）", Available: false);
            scopes.Add(selected);
        }
        _scopeTarget.ItemsSource = scopes;
        _scopeTarget.SelectedItem = selected;
        _loadingScope = false;
        RefreshScopeEditor();
        RefreshBotSettingsLabel();
    }

    private void RefreshBotSettingsLabel()
    {
        if (_baseline is not { } saved)
        {
            _botSettingsLabel.Text = "新机器人设置";
            return;
        }
        var name = string.IsNullOrEmpty(saved.Nickname) ? saved.AppId : saved.Nickname;
        var scope = saved.Scope == null ? GlobalScopeLabel :
            _availableTargets.FirstOrDefault(target => saved.Scope.Matches(target.Id, target.User))?.Name ?? "会话不可用";
        _botSettingsLabel.Text = $"{name} 的设置 · {scope}";
    }

    private void RefreshScopeEditor()
    {
        if (_loadingScope) return;
        var selected = _scopeTarget.SelectedItem as ScopeChoice;
        _scopeNote.Text = selected switch
        {
            { Available: false } => "已保存的会话不可用。请选择仍可使用的范围，再保存设置。",
            { Scope: not null } => "管理员只能管理所选会话。",
            _ => "管理员可管理所有允许远程操作的账号，包括以后新增的账号。",
        };
        RebuildLegacyGrants();
        RefreshMenuControls();
    }
    private void RefreshInteractiveControls()
    {
        bool privateCommands = _webhook.IsChecked == true;
        bool groupCommands = _groupWebhook.IsChecked == true;
        _callbackSettings.Visibility = privateCommands || groupCommands ? Visibility.Visible : Visibility.Collapsed;
        RefreshRecipientActions();
    }

    private NotificationBinding? SelectedBinding => (_bindings.SelectedItem as ListBoxItem)?.Tag as NotificationBinding;

    private void RebuildBindings(NotificationBinding? select=null)
    {
        select ??= SelectedBinding;
        _bindings.Items.Clear();
        foreach (var binding in _draftBindings)
        {
            var account=AccountDescription(binding.AccountFilter);
            var id=binding.Recipient.OpenId;
            var item = GrantItem($"{binding.Recipient.Label} · {ShortId(id)} · {RecipientRole(binding.Recipient)} · {account}", binding);
            item.ToolTip = id;
            AutomationProperties.SetHelpText(item, id);
            _bindings.Items.Add(item);
            if (binding==select) _bindings.SelectedItem=item;
        }
        if (_bindings.Items.Count == 1) _bindings.SelectedIndex = 0;
        if (_bindings.SelectedItem is { } selected) _bindings.ScrollIntoView(selected);
        RefreshRecipientActions();
    }

    private void RefreshRecipientActions()
    {
        var selected = SelectedBinding?.Recipient;
        _testNotification.IsEnabled = selected != null;
        _removeBinding.IsEnabled = selected != null;
        RefreshAdministration(selected);
        RefreshMenuControls();
    }

    private static string ShortId(string id) => id.Length <= 8 ? id : "…" + id[^8..];

    private string RecipientRole(QqDestination recipient)
    {
        if (recipient.Kind == QqDestinationKind.Group)
            return $"{_draftGroupManagers.Count(sender => sender.GroupOpenId == recipient.OpenId)} 位管理员";
        if (_draftPrivateManagers.Contains(recipient.OpenId)) return "管理员";
        return _draft.Any(grant => grant.OpenId == recipient.OpenId) ? "有旧版授权" : "仅接收通知";
    }

    private void RefreshAdministration(QqDestination? selected)
    {
        bool privateSelected = selected?.Kind == QqDestinationKind.Personal;
        _privateAdministration.Visibility = privateSelected ? Visibility.Visible : Visibility.Collapsed;
        _groupAdministration.Visibility = selected?.Kind == QqDestinationKind.Group ? Visibility.Visible : Visibility.Collapsed;
        if (privateSelected)
        {
            string id = selected!.OpenId;
            bool manager = _draftPrivateManagers.Contains(id);
            _togglePrivateManager.Content = manager ? "移除管理员身份" : "设为管理员";
            _privateAdminNote.Text = (_webhook.IsChecked == true ? "" : "私聊指令当前关闭。") +
                (_draft.Any(grant => grant.OpenId == id) ? "此人仍有旧版会话授权，可在高级设置撤销。" : "");
        }
        string? group = selected?.Kind == QqDestinationKind.Group ? selected.OpenId : null;
        if (_activeGroup != group) _groupMember.Clear();
        _activeGroup = group;
        var previous = (_groupManagers.SelectedItem as ListBoxItem)?.Tag as QqGroupSender;
        _groupManagers.Items.Clear();
        foreach (var manager in _draftGroupManagers.Where(item => item.GroupOpenId == group).OrderBy(item => item.MemberOpenId, StringComparer.Ordinal))
        {
            var item = GrantItem(ShortId(manager.MemberOpenId), manager);
            item.ToolTip = manager.MemberOpenId;
            AutomationProperties.SetHelpText(item, manager.MemberOpenId);
            _groupManagers.Items.Add(item);
            if (manager == previous) _groupManagers.SelectedItem = item;
        }
        _removeGroupManager.IsEnabled = _groupManagers.SelectedItem != null;
        _groupAdminNote.Text = (_groupWebhook.IsChecked == true ? "" : "群聊指令当前关闭。") +
            (_draftGroupGrants.Any(grant => grant.GroupOpenId == group) ? "此群另有旧版会话授权，可在高级设置撤销。" : "");
    }
    private string AccountDescription(string account)
    {
        bool scoped = _baseline != null ? _baseline.Scope != null :
            _scopeTarget.SelectedItem is ScopeChoice { Scope: not null };
        if (account.Length == 0) return scoped ? "所选会话的订阅" : "全部账号的订阅";
        return scoped ? $"指定会话中「{account}」的订阅" : $"「{account}」的订阅";
    }
    private CancellationToken BeginOperation(bool binding = false)
    {
        _operation=new();
        _busy=true;
        _bindingOperation = binding;
        _previousFocus=Keyboard.FocusedElement;
        _editActions.Visibility = Visibility.Collapsed;
        if (binding)
        {
            SetBindingInputsEnabled(false);
            _footerCard.Visibility = Visibility.Collapsed;
            _cancelBinding.Visibility = Visibility.Visible;
            _cancelBinding.Focus();
        }
        else
        {
            _editor.IsEnabled = false;
            _cancelOperation.Visibility = Visibility.Visible;
            _cancelOperation.Focus();
        }
        RefreshMenuControls();
        return _operation.Token;
    }
    private void EndOperation(bool restoreFocus = true)
    {
        _verifiedMatch = null;
        _verifiedEdit = null;
        ClearChallenge();
        _operation?.Dispose();
        _operation=null;
        _busy=false;
        if (_bindingOperation) SetBindingInputsEnabled(true);
        else _editor.IsEnabled = true;
        _bindingOperation = false;
        _footerCard.Visibility = Visibility.Visible;
        _editActions.Visibility = Visibility.Visible;
        _retryBinding.Visibility = Visibility.Collapsed;
        _cancelBinding.Visibility = Visibility.Collapsed;
        _cancelOperation.Visibility=Visibility.Collapsed;
        RefreshMenuControls();
        if (restoreFocus && _active && _previousFocus is { } previous) Keyboard.Focus(previous);
        _previousFocus=null;
    }

    private void SetBindingInputsEnabled(bool enabled)
    {
        _robotActions.IsEnabled = enabled;
        _robotList.IsEnabled = enabled;
        _credentials.IsEnabled = enabled;
        _bindingActions.IsEnabled = enabled;
        _bindingInputs.IsEnabled = enabled;
        _recipientList.IsEnabled = enabled;
        _commandsExpander.IsEnabled = enabled;
    }

    private void CancelOperation()
    {
        if (_savingBinding) return;
        if (_verifiedMatch != null)
        {
            EndOperation();
            _bindingFeedback.Text="已取消绑定。";
        }
        else _operation?.Cancel();
    }
    private async Task BindAsync()
    {
        if (!_active || _busy || ReadEdit() is not { } edit) return;
        _feedback.Text = "";
        _bindingFeedback.Text = edit.Port > 0
            ? "正在确认 QQ 消息接收通道。使用 Webhook 时可先在机器人私聊发送「我的ID」。"
            : "正在等待 QQ 网关连接，连接后会显示绑定 ID。";
        _bindingReplyVersion++;
        _bindingReplyStatus.Text = "";
        var ct = BeginOperation(binding: true);
        QqBindingMatch match;
        try
        {
            match = await _plugin.BindRecipientAsync(edit.AppId, edit.Secret, edit.Previous, code =>
            {
                Dispatcher.InvokeAsync(()=>
                {
                    if (ct.IsCancellationRequested || _operation?.Token!=ct || _verifiedMatch != null) return;
                    _bindingFeedback.Text = "请在 60 秒内把下方绑定 ID 发给机器人。私聊可直接发，在群里先 @机器人。收到后会自动保存。";
                    _challengeCode.Text = code;
                    _challenge.Visibility = Visibility.Visible;
                    _copyChallenge.Visibility = Visibility.Visible;
                    if (_active)
                    {
                        _copyChallenge.BringIntoView();
                        _copyChallenge.Focus();
                    }
                });
            }, ct, edit.Port);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { EndOperation(); _bindingFeedback.Text = "已取消绑定。"; return; }
        catch (Exception ex) { EndOperation(); _bindingFeedback.Text = "绑定失败 · " + ErrorText(ex); return; }

        if (match.Recipient.Kind == QqDestinationKind.Group && !QqTransport.ValidOpenId(match.GroupMemberOpenId))
        {
            EndOperation();
            _bindingFeedback.Text = "无法确认群内发码成员。请重新生成绑定 ID，在目标群 @机器人发送。";
            return;
        }
        ClearChallenge();
        _verifiedEdit = edit;
        _verifiedMatch = match;
        await SaveVerifiedBindingAsync();
    }

    private void CopyChallenge()
    {
        if (_challengeCode.Text.Length == 0) return;
        try
        {
            System.Windows.Clipboard.SetText(_challengeCode.Text);
            _copyStatus.Text = "绑定 ID 已复制。";
        }
        catch (ExternalException)
        {
            _challengeCode.Focus();
            _challengeCode.SelectAll();
            _copyStatus.Text = "暂时无法访问剪贴板，可手动复制已选中的 ID。";
        }
    }

    private void ClearChallenge()
    {
        _challenge.Visibility = Visibility.Collapsed;
        _copyChallenge.Visibility = Visibility.Collapsed;
        _challengeCode.Clear();
        _copyStatus.Text = "";
    }
    private async Task SaveVerifiedBindingAsync()
    {
        if (!_active || _savingBinding || _verifiedMatch is not { } match || _verifiedEdit is not { } edit) return;
        var binding = new NotificationBinding(match.Recipient, edit.BindingAccount);
        var bindings = edit.Bindings.ToList();
        AddBinding(bindings, binding);
        var privateManagers = edit.PrivateManagers.ToHashSet(StringComparer.Ordinal);
        var groupManagers = edit.GroupManagers.ToHashSet();
        if (match.Recipient.Kind == QqDestinationKind.Personal) privateManagers.Add(match.Recipient.OpenId);
        else if (match.GroupMemberOpenId is { } member) groupManagers.Add(new(match.Recipient.OpenId, member));
        _savingBinding = true;
        _retryBinding.Visibility = Visibility.Collapsed;
        _cancelBinding.IsEnabled = false;
        _bindingFeedback.Text = "已验证接收方，正在保存绑定…";
        BotConfig saved;
        try
        {
            saved = await SaveEditAsync(edit with
            {
                Bindings = bindings.ToArray(),
                PrivateManagers = privateManagers.ToArray(),
                GroupManagers = groupManagers.ToArray(),
            });
        }
        catch (Exception error)
        {
            if (!_active)
            {
                EndOperation(restoreFocus: false);
                return;
            }
            _bindingFeedback.Text = $"接收方已验证，保存绑定失败 · {ErrorText(error)}";
            ShowBindingRetry();
            return;
        }
        finally
        {
            _savingBinding = false;
            _cancelBinding.IsEnabled = true;
        }

        if (_verifiedEdit == null)
        {
            EndOperation(restoreFocus: false);
            return;
        }
        RefreshBots(edit.AppId);
        EndOperation(restoreFocus: false);
        RebuildBindings(binding);
        RefreshStatus();
        RefreshInteractiveControls();
        _bindingFeedback.Text = binding.Recipient.Kind == QqDestinationKind.Personal
            ? "已绑定 QQ 私聊。这个接收方已设为管理员。"
            : "已绑定 QQ群。发码成员已设为本群管理员。";
        var reply = ReportBindingReplyAsync(saved, match);
        QueueGroupMenusAfterSave(edit.Previous);
        if (_active) _testNotification.Focus();
        await reply;
    }

    private async Task ReportBindingReplyAsync(BotConfig saved, QqBindingMatch match)
    {
        int version = _bindingReplyVersion;
        _bindingReplyStatus.Text = "正在发送 QQ 绑定回复…";
        string message;
        try
        {
            await _plugin.SendBindingReplyAsync(saved, match);
            message = "QQ 绑定回复已发送。";
        }
        catch (OperationCanceledException) { message = "QQ 回复未确认 · 请求已取消或超时。"; }
        catch (Exception error) { message = $"QQ 回复未确认 · {QqTransport.LookupFailure(error)}"; }
        if (version == _bindingReplyVersion) _bindingReplyStatus.Text = message;
    }

    private void ShowBindingRetry()
    {
        _retryBinding.Visibility = Visibility.Visible;
        _retryBinding.Focus();
    }

    private static void AddBinding(List<NotificationBinding> bindings, NotificationBinding binding)
    {
        bindings.RemoveAll(item => item.Recipient == binding.Recipient &&
            string.Equals(item.AccountFilter, binding.AccountFilter, StringComparison.OrdinalIgnoreCase));
        bindings.Add(binding);
    }
    private void RemoveBinding()
    {
        if (_bindings.SelectedItem is not ListBoxItem {Tag:NotificationBinding binding}) return;
        _draftBindings.Remove(binding);
        if (!_draftBindings.Any(item => item.Recipient == binding.Recipient))
        {
            string id = binding.Recipient.OpenId;
            if (binding.Recipient.Kind == QqDestinationKind.Group)
            {
                _draftGroupManagers.RemoveWhere(manager => manager.GroupOpenId == id);
                _draftGroupGrants.RemoveAll(grant => grant.GroupOpenId == id);
            }
            else
            {
                _draftPrivateManagers.Remove(id);
                _draft.RemoveAll(grant => grant.OpenId == id);
            }
        }
        RebuildBindings();
        RebuildLegacyGrants();
        _feedback.Text = "已记录移除，点「保存设置」生效。移除最后一条接收方绑定时会一并取消相应授权。";
    }
    private async Task TestAsync()
    {
        if (_busy) return;
        if (_bindings.SelectedItem is not ListBoxItem {Tag:NotificationBinding binding})
        { _feedback.Text="请先选择要测试的通知接收方。"; return; }
        var ct=BeginOperation();
        _feedback.Text="正在发送测试通知…";
        try
        {
            await _plugin.TestNotificationAsync(_app.Text.Trim(),_secret.Password.Trim(),_baseline,binding,ct);
            _feedback.Text="已发送测试通知，请查看目标 QQ 对话。";
        }
        catch (OperationCanceledException) { _feedback.Text="已取消测试。"; }
        catch (Exception ex) { _feedback.Text="测试失败 · "+ErrorText(ex); }
        finally { EndOperation(); }
    }
    private static string ErrorText(Exception error) => error is ArgumentException or InvalidOperationException or TimeoutException or HttpRequestException or InvalidDataException
        ? error.Message : error.GetType().Name;
    private void RefreshMenuControls()
    {
        var saved = _baseline;
        MenuSynchronization? state = saved == null ? null : _menuSync.GetValueOrDefault(saved.AppId);
        var session = saved == null ? null : _plugin.Bots.FirstOrDefault(bot => bot.Config.AppId == saved.AppId);
        var shortcut = session?.ShortcutMenu;
        var group = saved == null ? null : SelectedGroup(saved);
        bool scopeIsSaved = saved != null && _scopeTarget.SelectedItem is ScopeChoice { Available: true } selection &&
            (saved.Scope == null ? selection.Scope == null :
                selection.Scope is { } scope && saved.Scope.Matches(scope.TargetId, scope.TargetUser));
        bool available = !_busy && scopeIsSaved;
        _privateMenuRow.Visibility = saved?.ReceivesCommands == true ? Visibility.Visible : Visibility.Collapsed;
        _syncShortcutMenu.IsEnabled = available && session is { Started: true } && ReferenceEquals(session.Config, saved) &&
            _webhook.IsChecked == true && shortcut?.Pending != true;
        _syncShortcutMenu.Content = shortcut is { Confirmed: false, Pending: false } ? "重试同步" : "检查私聊菜单";
        _privateMenuStatus.Text = shortcut?.Text is { Length: > 0 } message ? message : "QQ 私聊菜单尚未确认。";
        _syncGroupMenu.IsEnabled = available && saved!.GroupCommandsEnabled && _groupWebhook.IsChecked == true &&
            group != null && !GroupMenuPending(state, group);
        _groupMenuStatus.Text = group != null
            ? GroupMenuPending(state, group) ? "正在同步选中群的指令面板…" : state?.GroupStatus.GetValueOrDefault(group) ?? ""
            : state != null && (state.Current != null || state.Pending.Count != 0)
                ? "正在同步已绑定群的指令面板…" : "";
    }

    private static bool GroupMenuPending(MenuSynchronization? state, QqDestination group) =>
        state != null && (state.Pending.Contains(group) || state.Running && state.Current == group);

    private QqDestination? SelectedGroup(BotConfig saved)
    {
        if (_bindings.SelectedItem is not ListBoxItem { Tag: NotificationBinding binding }
            || binding.Recipient.Kind != QqDestinationKind.Group
            || !saved.Bindings.Any(item => item.Recipient == binding.Recipient)) return null;
        return binding.Recipient;
    }

    private void RetryShortcutMenu()
    {
        if (!_active || _busy || !_syncShortcutMenu.IsEnabled || _baseline is not { } saved) return;
        try { _plugin.RequestShortcutMenuSync(saved); }
        catch (Exception error) { _feedback.Text = "暂时无法同步 QQ 私聊菜单 · " + ErrorText(error); }
        RefreshMenuControls();
    }

    private void QueueSelectedGroupMenu()
    {
        if (!_active || _busy || !_syncGroupMenu.IsEnabled || _baseline is not { } saved ||
            SelectedGroup(saved) is not { } selected) return;
        QueueGroupMenus(saved.AppId, [selected]);
    }

    private void QueueGroupMenusAfterSave(BotConfig? previous)
    {
        if (_baseline is not { } saved) return;
        bool scopeChanged = previous?.Scope != saved.Scope;
        QqDestination[] groups = saved.GroupCommandsEnabled ? saved.Bindings.Select(binding => binding.Recipient)
            .Where(recipient => recipient.Kind == QqDestinationKind.Group && (scopeChanged ||
                previous?.GroupCommandsEnabled != true || !previous.Bindings.Any(binding => binding.Recipient == recipient)))
            .Distinct().ToArray() : [];
        QueueGroupMenus(saved.AppId, groups);
    }

    private void QueueGroupMenus(string appId, QqDestination[] groups)
    {
        if (groups.Length == 0) return;
        if (!_menuSync.TryGetValue(appId, out var state))
        {
            state = new MenuSynchronization();
            _menuSync.Add(appId, state);
        }
        state.Pending.UnionWith(groups);
        if (state.Running) RefreshMenuControls();
        else _ = PublishGroupMenusAsync(appId, state);
    }

    private BotConfig? LatestGroupMenuConfig(string appId, QqDestination group)
    {
        var saved = _plugin.Bots.FirstOrDefault(bot => bot.Config.AppId == appId)?.Config;
        return saved is { GroupCommandsEnabled: true } &&
            saved.Bindings.Any(binding => binding.Recipient == group) ? saved : null;
    }

    private async Task PublishGroupMenusAsync(string appId, MenuSynchronization state)
    {
        state.Running = true;
        try
        {
            while (state.Pending.Count != 0)
            {
                var group = state.Pending.First();
                state.Pending.Remove(group);
                state.Current = group;
                if (LatestGroupMenuConfig(appId, group) is not { } saved) continue;
                RefreshMenuControls();
                const string menu = "QQ群指令面板";
                string message;
                try
                {
                    var updated = await _plugin.SyncGroupPanelAsync(saved, group, CancellationToken.None);
                    message = updated ? $"已同步{menu}。" : $"{menu}已是最新配置。";
                }
                catch (OperationCanceledException) { message = $"{menu}同步已停止，可重试。"; }
                catch (Exception ex) { message = $"{menu}同步失败 · {ErrorText(ex)}"; }

                // A save may replace the configuration while QQ is processing this request.
                var latest = LatestGroupMenuConfig(appId, group);
                if (latest != null && !ReferenceEquals(latest, saved)) state.Pending.Add(group);
                else state.GroupStatus[group] = message;
            }
        }
        finally
        {
            state.Running = false;
            state.Current = null;
            if (!_plugin.Bots.Any(bot => bot.Config.AppId == appId)) _menuSync.Remove(appId);
            RefreshMenuControls();
        }
    }
    private async Task TogglePrivateManagerAsync()
    {
        if (_busy || SelectedBinding is not { Recipient: { Kind: QqDestinationKind.Personal } recipient }) return;
        bool saveNow = _baseline != null && !HasUnsavedChanges();
        bool added = _draftPrivateManagers.Add(recipient.OpenId);
        if (!added) _draftPrivateManagers.Remove(recipient.OpenId);
        string message = added ? "已设为管理员。" : "已移除管理员身份。";
        if (!added && _draft.Any(grant => grant.OpenId == recipient.OpenId))
            message += "仍有旧版会话授权，可在高级设置撤销。";
        await FinishAdministrationEditAsync(saveNow, message);
    }

    private async Task AddGroupManagerAsync()
    {
        if (_busy || _activeGroup is not { } group) return;
        string member = _groupMember.Text.Trim();
        if (!QqTransport.ValidOpenId(member))
        {
            _feedback.Text = "请填写此群的成员 OpenID。";
            _groupMember.Focus();
            return;
        }
        bool saveNow = _baseline != null && !HasUnsavedChanges();
        _groupMember.Clear();
        if (!_draftGroupManagers.Add(new(group, member)))
        {
            _feedback.Text = "此成员已经在该群的管理员列表中。";
            return;
        }
        await FinishAdministrationEditAsync(saveNow, "已添加群管理员。");
    }

    private async Task RemoveGroupManagerAsync()
    {
        if (_busy || _groupManagers.SelectedItem is not ListBoxItem { Tag: QqGroupSender sender } ||
            sender.GroupOpenId != _activeGroup) return;
        bool saveNow = _baseline != null && !HasUnsavedChanges();
        _draftGroupManagers.Remove(sender);
        string message = "已移除群管理员身份。";
        if (_draftGroupGrants.Any(grant => grant.GroupOpenId == sender.GroupOpenId && grant.MemberOpenId == sender.MemberOpenId))
            message += "该成员仍有旧版会话授权，可在高级设置撤销。";
        await FinishAdministrationEditAsync(saveNow, message);
    }

    private async Task FinishAdministrationEditAsync(bool saveNow, string message)
    {
        RebuildBindings();
        RebuildLegacyGrants();
        if (saveNow) await SaveAsync(message);
        else _feedback.Text = "已记录更改，点「保存设置」后一并生效。";
    }

    private void RebuildLegacyGrants()
    {
        _legacyGrants.Items.Clear();
        foreach (var grant in _draft)
            _legacyGrants.Items.Add(GrantItem(
                $"私聊 {ShortId(grant.OpenId)} · {GrantTargetLabel(grant.TargetId, grant.TargetUser)} · {DescribePermissions(grant.Permissions)}", grant));
        foreach (var grant in _draftGroupGrants)
            _legacyGrants.Items.Add(GrantItem(
                $"群 {ShortId(grant.GroupOpenId)} / 成员 {ShortId(grant.MemberOpenId)} · {GrantTargetLabel(grant.TargetId, grant.TargetUser)} · RDP", grant));
        _legacyPermissions.Visibility = _legacyGrants.HasItems ? Visibility.Visible : Visibility.Collapsed;
        _revokeLegacyGrant.IsEnabled = _legacyGrants.SelectedItem != null;
    }

    private static string DescribePermissions(BotPermission permissions)
    {
        List<string> names = ["会话状态"];
        if (permissions.HasFlag(BotPermission.Screenshot)) names.Add("截图");
        if (permissions.HasFlag(BotPermission.Actions)) names.Add("快捷动作");
        if (permissions.HasFlag(BotPermission.Rdp)) names.Add("RDP");
        if (permissions.HasFlag(BotPermission.Notifications)) names.Add("通知");
        if (permissions.HasFlag(BotPermission.FlowPictures)) names.Add("自动化截图");
        return string.Join("、", names);
    }

    private string GrantTargetLabel(string id, string user)
    {
        var savedScope = new BotTargetScope(id, user);
        var target = _availableTargets.FirstOrDefault(item => savedScope.Matches(item.Id, item.User));
        if (target == null) return $"{id}（会话不可用）";
        if (_scopeTarget.SelectedItem is ScopeChoice { Scope: { } selected } &&
            !savedScope.Matches(selected.TargetId, selected.TargetUser))
            return $"{target.Name}（超出使用范围）";
        return target.Name;
    }

    private async Task RevokeLegacyGrantAsync()
    {
        if (_busy || _legacyGrants.SelectedItem is not ListBoxItem selected) return;
        bool saveNow = _baseline != null && !HasUnsavedChanges();
        bool removed = selected.Tag switch
        {
            Grant grant => _draft.Remove(grant),
            GroupRdpGrant grant => _draftGroupGrants.Remove(grant),
            _ => false,
        };
        if (removed) await FinishAdministrationEditAsync(saveNow, "已撤销旧版授权。");
    }

    private async Task SaveAsync(string message = "已保存。")
    {
        if (_busy || ReadEdit() is not { } edit) return;
        var selected = SelectedBinding;
        var addedRecipient = edit.Bindings.LastOrDefault(binding =>
            edit.Previous?.Bindings.Any(existing => existing.Recipient == binding.Recipient) != true);
        _busy=true; _panel.IsEnabled=false;
        try
        {
            await SaveEditAsync(edit);
            RefreshBots(edit.AppId);
            RebuildBindings(addedRecipient ?? selected);
            _feedback.Text = message;
            QueueGroupMenusAfterSave(edit.Previous);
        }
        catch(Exception ex) { _feedback.Text=ex is ArgumentException or InvalidOperationException?ex.Message:"保存失败 · "+ex.GetType().Name; }
        finally { _panel.IsEnabled=true; _busy=false; RefreshMenuControls(); }
    }

    private BotEdit? ReadEdit()
    {
        if (!ReadCredentials(out var id, out var secret) || !ReadBotOptions(out var nickname, out var scope) ||
            !ReadPort(out var port) || !ReadBindingAccount(out var account) ||
            !ReadManualBindings(account, out var bindings, out var privateManagers)) return null;
        return new(id, secret, port, _webhook.IsChecked == true, _groupWebhook.IsChecked == true,
            _draft.ToArray(), bindings, _draftGroupGrants.ToArray(), _baseline, nickname, scope, account,
            privateManagers, _draftGroupManagers.ToArray());
    }

    private Task<BotConfig> SaveEditAsync(BotEdit edit) => _plugin.SaveAsync(edit.AppId, edit.Secret, edit.Port, edit.PrivateCommands,
        edit.Grants, edit.Bindings, edit.GroupCommands, edit.GroupGrants, edit.Previous, edit.Nickname, edit.Scope,
        edit.PrivateManagers, edit.GroupManagers);

    private bool ReadManualBindings(string account, out NotificationBinding[] bindings, out string[] privateManagers)
    {
        bindings = _draftBindings.ToArray();
        privateManagers = _draftPrivateManagers.ToArray();
        string privateId = _privateRecipient.Text.Trim();
        string groupId = _groupRecipient.Text.Trim();
        if (privateId.Length == 0 && groupId.Length == 0) return true;
        if (privateId.Length != 0 && !QqTransport.ValidOpenId(privateId))
        {
            _feedback.Text = "请填写有效的私聊 OpenID，或留空。";
            _manualOpenIds.IsExpanded = true;
            _privateRecipient.Focus();
            return false;
        }
        if (groupId.Length != 0 && !QqTransport.ValidOpenId(groupId))
        {
            _feedback.Text = "请填写有效的群 OpenID，或留空。";
            _manualOpenIds.IsExpanded = true;
            _groupRecipient.Focus();
            return false;
        }
        var updated = _draftBindings.ToList();
        if (privateId.Length != 0)
        {
            var recipient = new QqDestination(QqDestinationKind.Personal, privateId);
            if (!updated.Any(binding => binding.Recipient == recipient) &&
                _baseline?.Bindings.Any(binding => binding.Recipient == recipient) != true)
                privateManagers = privateManagers.Append(privateId).Distinct(StringComparer.Ordinal).ToArray();
            AddBinding(updated, new(recipient, account));
        }
        if (groupId.Length != 0)
            AddBinding(updated, new(new(QqDestinationKind.Group, groupId), account));
        bindings = updated.ToArray();
        return true;
    }

    private bool ReadBindingAccount(out string account)
    {
        account = _notificationAccount.Text.Trim();
        if (!account.Any(char.IsControl)) return true;
        _feedback.Text = "请输入单行 Windows 用户名。";
        _filterOptions.IsExpanded = true;
        _notificationAccount.Focus();
        return false;
    }

    private bool ReadBotOptions(out string? nickname, out BotTargetScope? scope)
    {
        var name = _nickname.Text.Trim();
        nickname = name.Length == 0 ? null : name;
        scope = null;
        if (name.Length > 64 || name.Any(char.IsControl))
        {
            _feedback.Text = "请填写最多 64 字且不含控制字符的机器人昵称。";
            _botSettingsExpander.IsExpanded = true;
            _nickname.Focus();
            return false;
        }
        if (_scopeTarget.SelectedItem is ScopeChoice { Available: true } selected)
        {
            if (selected.Scope == null || ScopeIsAvailable(selected.Scope))
            {
                scope = selected.Scope;
                return true;
            }
        }
        _feedback.Text = "请选择全局管理或一个仍可使用的会话。";
        _botSettingsExpander.IsExpanded = true;
        _scopeTarget.Focus();
        return false;
    }

    private static bool ScopeIsAvailable(BotTargetScope scope) =>
        ModuleMessaging.Targets().Any(target => scope.Matches(target.Id, target.User));

    private bool ReadCredentials(out string id, out string secret)
    {
        var appId = _app.Text.Trim();
        id = appId;
        secret = _secret.Password.Trim();
        if (id.Length is < 1 or > 32 || !id.All(char.IsAsciiDigit))
        {
            _feedback.Text = "请填写数字 AppID。";
            _botSettingsExpander.IsExpanded = true;
            _app.Focus();
            return false;
        }
        if (_baseline == null && _plugin.Bots.Any(bot => bot.Config.AppId == appId))
        {
            _feedback.Text = "此 AppID 已存在，请先选择已保存的机器人。";
            _bots.Focus();
            return false;
        }
        if ((_baseline == null && secret.Length == 0) || secret.Length > 512)
        {
            _feedback.Text = "请填写有效的 AppSecret。";
            _botSettingsExpander.IsExpanded = true;
            _secret.Focus();
            return false;
        }
        return true;
    }

    private bool ReadPort(out int port)
    {
        bool parsed = int.TryParse(_port.Text, out port);
        if (_webhook.IsChecked != true && _groupWebhook.IsChecked != true) return true;
        if (string.IsNullOrWhiteSpace(_port.Text) || parsed && port == 0) return true;
        if (!parsed || port is < 1024 or > 65535)
            _feedback.Text = "旧回调监听端口应为 1024–65535，使用 QQ 网关时留空。";
        else
        {
            int candidate = port;
            if (!_plugin.Bots.Any(bot => bot.Config.AppId != SelectedId && bot.Config.UsesWebhook && bot.Config.Port == candidate))
                return true;
            _feedback.Text = "该端口已被其他 QQ 机器人使用，请选择另一个本机端口。";
        }
        _botSettingsExpander.IsExpanded = true;
        _commandsExpander.IsExpanded = true;
        _port.Focus();
        return false;
    }
    private async Task DeleteAsync()
    {
        if (_busy || SelectedId is not {} id || !ThemedMessage.Confirm(Window.GetWindow(this), "删除 QQ 机器人",
            $"删除机器人 {id} 及其会话授权？", danger: true)) return;
        _busy=true; _panel.IsEnabled=false;
        try
        {
            await _plugin.RemoveAsync(id, _baseline);
            if (_menuSync.GetValueOrDefault(id) is { Running: false }) _menuSync.Remove(id);
            RefreshBots(null);
        }
        catch(Exception ex) { _feedback.Text="删除失败 · "+ex.GetType().Name; }
        finally { _panel.IsEnabled=true; _busy=false; RefreshMenuControls(); }
    }
}
