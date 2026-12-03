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
    private readonly QqBotPlugin _plugin;
    private readonly Grid _panel = new() { MaxWidth = 1150, Margin = new Thickness(12, 0, 12, 12) };
    private readonly StackPanel _editor = new(), _interactive = new();
    private readonly StackPanel _callbackSettings = new(), _groupInteractive = new();
    private readonly StackPanel _scopeTargetField = new();
    private readonly StackPanel _challenge = new() { Visibility = Visibility.Collapsed };
    private readonly WrapPanel _editActions;
    private readonly Expander _botSettingsExpander, _commandsExpander;
    private readonly TextBlock _settingsHeading = Heading("机器人配置"), _guideHeading = Heading("QQ 配置教程");
    private readonly ListBox _bots = GrantList();
    private readonly ComboBox _scopeMode = new() { ItemsSource = new[] { "全局（全部会话）", "指定会话" } }, _scopeTarget = new();
    private readonly ComboBox _targets=new();
    private readonly ComboBox _boundGroups=new(), _groupTargets=new();
    private readonly TextBox _app=new(), _port=new(), _openId=new(), _notificationAccount=new() { MaxLength=128 };
    private readonly TextBox _nickname = new() { MaxLength = 64 };
    private readonly TextBox _challengeCode = new() { IsReadOnly = true };
    private readonly PasswordBox _secret=new();
    private readonly CheckBox _webhook=new() { Content="启用 QQ 私聊指令（Webhook）", Margin=new Thickness(0,12,0,4) };
    private readonly CheckBox _groupWebhook=new() { Content="启用 QQ 群聊指令（Webhook）", Margin=new Thickness(0,4,0,4) };
    private readonly TextBox _groupMember=new() { MaxLength=256 };
    private readonly TextBlock _status = StatusText(), _feedback = StatusText();
    private readonly TextBlock _botSettingsLabel = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _scopeNote = Label(""), _copyStatus = StatusText();
    private readonly ListBox _grants = GrantList(), _bindings = GrantList(), _groupGrants = GrantList();
    private readonly Dictionary<BotPermission,CheckBox> _choices=[];
    private readonly List<Grant> _draft=[];
    private readonly List<NotificationBinding> _draftBindings=[];
    private readonly List<GroupRdpGrant> _draftGroupGrants=[];
    private readonly Button _cancelOperation, _retryBinding, _copyChallenge, _deleteBot, _testNotification, _removeBinding, _syncShortcutMenu, _syncGroupMenu;
    private CancellationTokenSource? _operation;
    private NotificationBinding? _verifiedBinding;
    private IInputElement? _previousFocus;
    private BotConfig? _baseline;
    private MessagingTarget[] _availableTargets = [];
    private string? _draftOwnerId;
    private bool _loading, _loadingScope, _active, _busy, _savingBinding;
    private string? SelectedId => (_bots.SelectedItem as ListBoxItem)?.Tag as string;

    internal QqBotView(QqBotPlugin plugin)
    {
        _plugin = plugin;
        SetResourceReference(ForegroundProperty, "TextPrimary");
        SetResourceReference(FontFamilyProperty, "UiFont");
        FontSize = 13;
        _panel.RowDefinitions.Add(new RowDefinition());
        _panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _panel.Children.Add(new ScrollViewer
        {
            Content = new ModuleSettingsColumns(_editor, BuildGuide()),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        Content = _panel;

        var robots = Section(_editor, _settingsHeading);
        Field(robots, "已保存的机器人", _bots, "暂无已保存的机器人");
        robots.Children.Add(Row(Button("新增机器人", (_, _) => NewBot()),
            Button("查看配置教程", (_, _) => FocusHeading(_guideHeading))));
        var botSettings = new StackPanel();
        _botSettingsExpander = Expandable(_botSettingsLabel, botSettings);
        _editor.Children.Add(_botSettingsExpander);
        var credentials = Section(botSettings, Heading("凭据与使用范围"));
        credentials.Children.Add(_status);
        Field(credentials, "机器人昵称（可选）", _nickname);
        var credentialFields = new Grid();
        credentialFields.ColumnDefinitions.Add(new ColumnDefinition());
        credentialFields.ColumnDefinitions.Add(new ColumnDefinition());
        var appId = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
        var appSecret = new StackPanel { Margin = new Thickness(6, 0, 0, 0) };
        Grid.SetColumn(appSecret, 1);
        Field(appId, "AppID", _app);
        Field(appSecret, "AppSecret", _secret);
        credentialFields.Children.Add(appId);
        credentialFields.Children.Add(appSecret);
        credentials.Children.Add(credentialFields);
        _secret.ToolTip="编辑已有机器人时，留空可沿用已保存的凭据";
        Field(credentials, "使用范围", _scopeMode);
        Field(_scopeTargetField, "指定的会话", _scopeTarget, "选择一个会话");
        _scopeTarget.DisplayMemberPath = nameof(MessagingTarget.Name);
        credentials.Children.Add(_scopeTargetField);
        credentials.Children.Add(_scopeNote);

        var recipients = Section(botSettings, Heading("通知接收方"));
        recipients.Children.Add(Row(
            Button("绑定QQ", async (_, _) => await BindAsync(QqDestinationKind.Personal), "DesktopButton"),
            Button("绑定群", async (_, _) => await BindAsync(QqDestinationKind.Group), "DesktopButton")));
        var filter = new StackPanel();
        Field(filter, "Windows 用户名", _notificationAccount);
        filter.Children.Add(Label("要筛选通知，请在绑定前填写。留空时接收此机器人使用范围内的订阅。"));
        var filterLabel = new TextBlock { Text = "按 Windows 用户筛选（可选）", TextWrapping = TextWrapping.Wrap };
        var filterOptions = Expandable(filterLabel, filter);
        _notificationAccount.TextChanged += (_, _) =>
        {
            var account = _notificationAccount.Text.Trim();
            filterLabel.Text = account.Length == 0 ? "按 Windows 用户筛选（可选）" : $"按 Windows 用户筛选（{account}）";
        };
        recipients.Children.Add(filterOptions);
        Field(recipients, "接收方列表", _bindings, "暂无接收方");
        _testNotification = Button("发送测试通知", async (_, _) => await TestAsync());
        _removeBinding = Button("移除选中接收方", (_, _) => RemoveBinding());
        recipients.Children.Add(Row(_testNotification, _removeBinding));
        _syncGroupMenu=Button("为选中群同步指令面板",async (_,_)=>await SyncGroupMenuAsync());
        _syncGroupMenu.ToolTip="先保存已验证的 QQ 群绑定，并启用 QQ 群聊指令。面板只对选中群生效。";
        ToolTipService.SetShowOnDisabled(_syncGroupMenu,true);

        var advanced = Section(botSettings, Heading("高级设置"));
        var commands = new StackPanel();
        _commandsExpander = Expandable("聊天指令与会话授权", commands);
        advanced.Children.Add(_commandsExpander);
        commands.Children.Add(Label("新机器人默认启用私聊和群聊指令。会话操作需逐一授权。"));
        commands.Children.Add(_webhook);
        commands.Children.Add(_groupWebhook);
        commands.Children.Add(_callbackSettings);
        Field(_callbackSettings,"回调监听端口（本机）",_port);
        commands.Children.Add(_interactive);
        _interactive.Children.Add(Heading("私聊授权"));
        _syncShortcutMenu=Button("同步 QQ 快捷菜单",async (_,_)=>await SyncShortcutMenuAsync());
        _syncShortcutMenu.ToolTip="先启用并保存私聊指令。同步将加入所有用户可见的 QQ 单聊菜单。";
        ToolTipService.SetShowOnDisabled(_syncShortcutMenu,true);
        _interactive.Children.Add(Row(_syncShortcutMenu));
        Field(_interactive, "已授权的用户和会话", _grants, "暂无私聊授权");
        Field(_interactive,"用户 OpenID（在 QQ 私聊发送「我的ID」获取）",_openId);
        Field(_interactive, "绑定会话", _targets, "选择会话");
        _targets.DisplayMemberPath = nameof(MessagingTarget.Name);
        var permissions=new WrapPanel();
        foreach(var (p,title) in new[]{(BotPermission.Screenshot,"请求截图"),(BotPermission.Actions,"执行快捷动作"),
            (BotPermission.Rdp,"启动和注销 RDP"),(BotPermission.Notifications,"接收订阅通知"),(BotPermission.FlowPictures,"接收自动化截图")})
        {
            var check=new CheckBox{Content=title,Margin=new Thickness(0,3,14,3)};
            _choices[p]=check; permissions.Children.Add(check);
        }
        _interactive.Children.Add(permissions);
        _interactive.Children.Add(Row(Button("加入或更新授权",(_,_)=>EditGrant()),Button("移除选中授权",(_,_)=>RemoveGrant())));
        commands.Children.Add(_groupInteractive);
        _groupInteractive.Children.Add(Heading("群聊授权"));
        _groupInteractive.Children.Add(Label("群聊指令和回复对群成员可见。同步指令面板前，先在接收方列表选中已保存的群。"));
        _groupInteractive.Children.Add(Row(_syncGroupMenu));
        Field(_groupInteractive, "已绑定的 QQ 群", _boundGroups, "选择已绑定的群");
        _boundGroups.DisplayMemberPath = nameof(GroupOption.Label);
        Field(_groupInteractive,"群内成员 OpenID",_groupMember);
        Field(_groupInteractive, "允许启动或注销的 RDP 会话", _groupTargets, "选择 RDP 会话");
        _groupTargets.DisplayMemberPath = nameof(MessagingTarget.Name);
        _groupInteractive.Children.Add(Row(Button("加入或更新群成员授权",(_,_)=>EditGroupGrant()),
            Button("移除选中群成员授权",(_,_)=>RemoveGroupGrant())));
        Field(_groupInteractive, "已授权的群成员和会话", _groupGrants, "暂无群聊授权");

        var footer = new StackPanel();
        var footerCard = Card(footer);
        footerCard.Margin = new Thickness(0, 8, 0, 0);
        footerCard.Padding = new Thickness(14, 8, 14, 8);
        Grid.SetRow(footerCard, 1);
        _panel.Children.Add(footerCard);
        footer.Children.Add(_feedback);
        _copyChallenge = Button("复制验证码", (_, _) => CopyChallenge());
        Field(_challenge, "发送到 QQ 的验证码", _challengeCode);
        _challengeCode.SetResourceReference(FontFamilyProperty, "MonoFont");
        _challenge.Children.Add(Row(_copyChallenge, _copyStatus));
        footer.Children.Add(_challenge);
        _retryBinding = Button("重试保存绑定", async (_, _) => await SaveVerifiedBindingAsync(), "PrimaryButton");
        _retryBinding.Visibility = Visibility.Collapsed;
        _cancelOperation=Button("取消",(_,_)=>CancelOperation());
        _cancelOperation.Visibility=Visibility.Collapsed;
        footer.Children.Add(Row(_retryBinding, _cancelOperation));
        _deleteBot = Button("删除此机器人", async (_, _) => await DeleteAsync());
        _editActions = Row(Button("保存设置", async (_, _) => await SaveAsync(), "PrimaryButton"), _deleteBot);
        footer.Children.Add(_editActions);
        _webhook.Checked+=(_,_)=>RefreshInteractiveControls();
        _webhook.Unchecked+=(_,_)=>RefreshInteractiveControls();
        _groupWebhook.Checked+=(_,_)=>RefreshInteractiveControls();
        _groupWebhook.Unchecked+=(_,_)=>RefreshInteractiveControls();
        _app.TextChanged+=(_,_)=>ClearBindingsForChangedApp();
        _bots.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            LoadBot(SelectedId);
            _botSettingsExpander.IsExpanded = true;
        };
        _scopeMode.SelectionChanged += (_, _) => RefreshScopeEditor();
        _scopeTarget.SelectionChanged += (_, _) => RefreshScopeEditor();
        _grants.SelectionChanged+=(_,_)=>LoadGrant();
        _groupGrants.SelectionChanged+=(_,_)=>LoadGroupGrant();
        _bindings.SelectionChanged += (_, _) => RefreshRecipientActions();
        RefreshBots(null);
        _botSettingsExpander.IsExpanded = SelectedId == null;
    }

    private static Border Card(FrameworkElement content)
    {
        var card = new Border { Child = content };
        card.SetResourceReference(StyleProperty, "DesktopCard");
        return card;
    }

    private static StackPanel Section(Panel parent, TextBlock title)
    {
        var content = new StackPanel();
        content.Children.Add(title);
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
        AddGuideStep(guide, "1. 在 QQ 开放平台获取凭据",
            "打开 QQ 开放平台，在机器人的「开发管理」复制 AppID 和 AppSecret。填入机器人设置，可加昵称方便区分。手机 QQ 先添加机器人，绑定群聊时还要把它加入目标群。");
        AddGuideStep(guide, "2. 复制验证码并发给机器人",
            "点击「绑定QQ」或「绑定群」，复制验证码。在 60 秒内私聊机器人发送验证码，或者在目标群 @机器人 后发送。验证通过后，SoulLink 会自动保存接收方。");
        AddGuideStep(guide, "3. 检查通知与菜单",
            "可发送测试通知检查消息是否送达。在「消息订阅」启用所需规则，并在 QQ 开放平台允许机器人发送主动消息。使用聊天指令时，可在高级设置同步对应范围的 QQ 官方菜单。");

        var instructions = new StackPanel();
        instructions.Children.Add(Label("全局机器人使用全局菜单，可以给已授权的用户提供多个会话。指定会话机器人使用单会话菜单，用户仅可操作所选会话。"));
        instructions.Children.Add(Label("在 QQ 开放平台订阅所需的私聊事件和群聊 @机器人事件，并确认回调验证成功。"));
        var callback = Label("");
        callback.SetBinding(TextBlock.TextProperty, new Binding(nameof(TextBox.Text))
        {
            Source = _port,
            StringFormat = "本机回调地址  http://127.0.0.1:{0}/qqbot/"
        });
        instructions.Children.Add(callback);
        instructions.Children.Add(Label("授权前，让成员在私聊或已绑定的群里向机器人发送「我的ID」。在对应授权区填入返回的 OpenID、选择会话和权限，再保存机器人。群内发送时需要 @机器人。"));
        instructions.Children.Add(Label("已保存并启用指令后，可同步 QQ 快捷菜单。群指令面板仅同步到在「接收方列表」选中的已绑定群。"));
        guide.Children.Add(Expandable("聊天指令配置说明", instructions));
        guide.Children.Add(Row(Button("返回机器人设置", (_, _) => FocusHeading(_settingsHeading))));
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

    private static void FocusHeading(TextBlock heading)
    {
        heading.BringIntoView();
        heading.Focus();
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
        var bot=_plugin.Bots.FirstOrDefault(b=>b.Config.AppId==SelectedId);
        _status.Text=bot?.Status ?? "";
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
        }
        finally { _loading = false; }
    }

    private void NewBot()
    {
        _botSettingsExpander.IsExpanded = true;
        if (_bots.SelectedIndex == -1) LoadBot(null);
        else _bots.SelectedIndex = -1;
        _app.Focus();
    }
    private void LoadBot(string? id)
    {
        var bot=_plugin.Bots.FirstOrDefault(b=>b.Config.AppId==id);
        _baseline=bot?.Config;
        _draftOwnerId=null;
        _deleteBot.IsEnabled = id != null;
        _app.Text=id??""; _app.IsReadOnly=id!=null; _secret.Clear();
        _nickname.Text = bot?.Config.Nickname ?? "";
        var used=_plugin.Bots.Where(b=>b.Config.UsesWebhook).Select(b=>b.Config.Port).ToHashSet();
        _port.Text=(bot?.Config.Port??Enumerable.Range(18450,1024).FirstOrDefault(p=>!used.Contains(p))).ToString();
        _webhook.IsChecked = bot?.Config.ReceivesCommands ?? true;
        _groupWebhook.IsChecked = bot?.Config.GroupCommandsEnabled ?? true;
        RefreshInteractiveControls();
        _groupMember.Clear();
        _openId.Clear(); foreach(var c in _choices.Values) c.IsChecked=false;
        _draft.Clear(); if (bot!=null) _draft.AddRange(bot.Config.Grants);
        _draftBindings.Clear(); if (bot!=null) _draftBindings.AddRange(bot.Config.Bindings);
        _draftGroupGrants.Clear(); if (bot!=null) _draftGroupGrants.AddRange(bot.Config.GroupGrants);
        _notificationAccount.Clear();
        _bindings.SelectedIndex = -1;
        LoadScope();
        RebuildBindings(); RefreshStatus(); _feedback.Text="";
    }

    private void LoadScope()
    {
        _loadingScope = true;
        _availableTargets = ModuleMessaging.Targets();
        _scopeTarget.ItemsSource = _availableTargets;
        var saved = _baseline?.Scope;
        _scopeMode.SelectedIndex = saved == null ? 0 : 1;
        _scopeTarget.SelectedItem = saved == null ? null : _availableTargets.FirstOrDefault(target => saved.Matches(target.Id, target.User));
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
        var scope = saved.Scope == null ? "全局" :
            _availableTargets.FirstOrDefault(target => saved.Scope.Matches(target.Id, target.User))?.Name ?? "指定会话不可用";
        _botSettingsLabel.Text = $"{name} 的设置 · {scope}";
    }

    private void RefreshScopeEditor()
    {
        if (_loadingScope) return;
        bool specific = _scopeMode.SelectedIndex == 1;
        _scopeTargetField.Visibility = specific ? Visibility.Visible : Visibility.Collapsed;
        var target = _scopeTarget.SelectedItem as MessagingTarget;
        _scopeNote.Text = specific
            ? target == null && _baseline?.Scope != null
                ? "已保存的会话不可用。请选择仍可使用的会话，再保存设置。"
                : "使用单会话菜单，只能操作选中的会话。现有机器人的范围修改由「保存设置」应用。"
            : "使用全局菜单，可操作全部获授权会话。现有机器人的范围修改由「保存设置」应用。";
        MessagingTarget[] targets = _scopeMode.SelectedIndex == 0 ? _availableTargets : target != null ? [target] : [];
        _targets.ItemsSource = targets;
        _targets.SelectedIndex = specific && targets.Length == 1 ? 0 : -1;
        var groupTargets = targets.Where(item => item.Id != QuickActionPlan.PrimaryId).ToArray();
        _groupTargets.ItemsSource = groupTargets;
        _groupTargets.SelectedIndex = specific && groupTargets.Length == 1 ? 0 : -1;
        RebuildGrants();
        RebuildGroupGrants();
    }
    private void RefreshInteractiveControls()
    {
        bool privateCommands = _webhook.IsChecked == true;
        bool groupCommands = _groupWebhook.IsChecked == true;
        _callbackSettings.Visibility = privateCommands || groupCommands ? Visibility.Visible : Visibility.Collapsed;
        _interactive.Visibility = privateCommands ? Visibility.Visible : Visibility.Collapsed;
        _groupInteractive.Visibility = groupCommands ? Visibility.Visible : Visibility.Collapsed;
        _syncShortcutMenu.IsEnabled = privateCommands && _baseline?.ReceivesCommands == true;
        RefreshGroupMenuState();
    }
    private void ClearBindingsForChangedApp()
    {
        if (_draftOwnerId == null || _draftOwnerId == _app.Text.Trim()) return;
        _draftOwnerId=null;
        _draftBindings.Clear();
        _draft.Clear();
        _draftGroupGrants.Clear();
        RebuildBindings(); RebuildGrants();
        _feedback.Text="AppID 已更改，请用新机器人重新绑定。";
    }
    private void RebuildBindings(NotificationBinding? select=null)
    {
        select ??= (_bindings.SelectedItem as ListBoxItem)?.Tag as NotificationBinding;
        _bindings.Items.Clear();
        foreach (var binding in _draftBindings)
        {
            var account=AccountDescription(binding.AccountFilter);
            var id=binding.Recipient.OpenId;
            var item = GrantItem($"{binding.Recipient.Label} · …{id[Math.Max(0,id.Length-8)..]} · {account}", binding);
            _bindings.Items.Add(item);
            if (binding==select) _bindings.SelectedItem=item;
        }
        if (_bindings.Items.Count == 1) _bindings.SelectedIndex = 0;
        RefreshBoundGroups();
        RefreshRecipientActions();
    }

    private void RefreshRecipientActions()
    {
        _testNotification.IsEnabled = _bindings.SelectedItem != null;
        _removeBinding.IsEnabled = _bindings.SelectedItem != null;
        RefreshGroupMenuState();
    }
    private string AccountDescription(string account)
    {
        bool scoped = _baseline != null ? _baseline.Scope != null : _scopeMode.SelectedIndex == 1;
        if (account.Length == 0) return scoped ? "指定会话的订阅" : "本登录账号的全部订阅";
        return scoped ? $"指定会话中「{account}」的订阅" : $"「{account}」的订阅";
    }
    private CancellationToken BeginOperation()
    {
        _operation=new();
        _busy=true;
        _previousFocus=Keyboard.FocusedElement;
        _editor.IsEnabled=false;
        _editActions.Visibility = Visibility.Collapsed;
        _cancelOperation.Visibility=Visibility.Visible;
        _cancelOperation.Focus();
        return _operation.Token;
    }
    private void EndOperation(bool restoreFocus = true)
    {
        _verifiedBinding = null;
        ClearChallenge();
        _operation?.Dispose();
        _operation=null;
        _busy=false;
        _editor.IsEnabled=true;
        _editActions.Visibility = Visibility.Visible;
        _retryBinding.Visibility = Visibility.Collapsed;
        _cancelOperation.Visibility=Visibility.Collapsed;
        if (restoreFocus && _active && _previousFocus is { } previous) Keyboard.Focus(previous);
        _previousFocus=null;
    }
    private void CancelOperation()
    {
        if (_savingBinding) return;
        if (_verifiedBinding != null)
        {
            EndOperation();
            _feedback.Text="已取消绑定。";
        }
        else _operation?.Cancel();
    }
    private async Task BindAsync(QqDestinationKind kind)
    {
        if (!_active || _busy || !ReadCredentials(out var id, out var secret)) return;
        var account=_notificationAccount.Text.Trim();
        if (account.Any(char.IsControl))
        {
            _feedback.Text = "请输入单行 Windows 用户名。";
            _notificationAccount.Focus();
            return;
        }
        if (_baseline == null && (!ReadBotOptions(out _, out _) || !ReadPort(out _))) return;
        if (_baseline?.Scope is { } savedScope && !ScopeIsAvailable(savedScope))
        {
            _feedback.Text = "已保存的指定会话不可用。请先选择可用会话并保存设置，再绑定接收方。";
            if (_scopeTarget.IsVisible) _scopeTarget.Focus();
            else _scopeMode.Focus();
            return;
        }
        var ct=BeginOperation();
        _feedback.Text="正在连接 QQ 网关…";
        QqDestination recipient;
        try
        {
            recipient = await _plugin.BindRecipientAsync(id, secret, _baseline, kind, code=>
            {
                Dispatcher.InvokeAsync(()=>
                {
                    if (ct.IsCancellationRequested || _operation?.Token!=ct || _verifiedBinding != null) return;
                    _feedback.Text=kind==QqDestinationKind.Personal
                        ? $"请在 60 秒内私聊机器人发送验证码，发送后自动保存。此私聊将接收{AccountDescription(account)}。"
                        : $"请在 60 秒内到目标群 @机器人 发送验证码，发送后自动保存。群成员将看到{AccountDescription(account)}。";
                    _challengeCode.Text = code;
                    _challenge.Visibility = Visibility.Visible;
                    if (_active) _copyChallenge.Focus();
                });
            },ct);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { EndOperation(); _feedback.Text="已取消绑定。"; return; }
        catch (Exception ex) { EndOperation(); _feedback.Text="绑定失败 · "+ErrorText(ex); return; }

        ClearChallenge();
        _verifiedBinding = new NotificationBinding(recipient, account);
        await SaveVerifiedBindingAsync();
    }

    private void CopyChallenge()
    {
        if (_challengeCode.Text.Length == 0) return;
        try
        {
            System.Windows.Clipboard.SetText(_challengeCode.Text);
            _copyStatus.Text = "验证码已复制。";
        }
        catch (ExternalException)
        {
            _challengeCode.Focus();
            _challengeCode.SelectAll();
            _copyStatus.Text = "暂时无法访问剪贴板，可手动复制选中的验证码。";
        }
    }

    private void ClearChallenge()
    {
        _challenge.Visibility = Visibility.Collapsed;
        _challengeCode.Clear();
        _copyStatus.Text = "";
    }
    private async Task SaveVerifiedBindingAsync()
    {
        if (!_active || _savingBinding || _verifiedBinding is not { } binding) return;
        var id = _app.Text.Trim();
        var saved = _baseline;
        var nickname = saved?.Nickname;
        var scope = saved?.Scope;
        if (saved == null && !ReadBotOptions(out nickname, out scope, focusField: false))
        {
            ShowBindingRetry();
            return;
        }
        var bindings = saved?.Bindings.ToList() ?? [];
        AddBinding(bindings, binding);
        var port = saved?.Port ?? 0;
        if (saved == null) int.TryParse(_port.Text, out port);
        var privateCommands = saved?.ReceivesCommands ?? (_webhook.IsChecked == true);
        var groupCommands = saved?.GroupCommandsEnabled ?? (_groupWebhook.IsChecked == true);
        _savingBinding = true;
        _retryBinding.Visibility = Visibility.Collapsed;
        _cancelOperation.IsEnabled = false;
        _feedback.Text = "已验证接收方，正在保存绑定…";
        string? error = null;
        try
        {
            await _plugin.SaveAsync(id, _secret.Password.Trim(), port, privateCommands, saved?.Grants ?? [],
                bindings.ToArray(), groupCommands, saved?.GroupGrants ?? [], saved, nickname, scope);
        }
        catch (Exception ex) { error = ErrorText(ex); }
        finally
        {
            _savingBinding = false;
            _cancelOperation.IsEnabled = true;
        }
        if (error != null)
        {
            if (!_active)
            {
                EndOperation(restoreFocus: false);
                return;
            }
            _feedback.Text = $"接收方已验证，保存绑定失败 · {error}";
            ShowBindingRetry();
            return;
        }

        _baseline = _plugin.Bots.FirstOrDefault(bot => bot.Config.AppId == id)?.Config;
        SelectSavedBot(id);
        RefreshBotSettingsLabel();
        _app.IsReadOnly = true;
        _secret.Clear();
        _deleteBot.IsEnabled = true;
        AddBinding(_draftBindings, binding);
        EndOperation(restoreFocus: false);
        RebuildBindings(binding);
        RefreshStatus();
        RefreshInteractiveControls();
        _feedback.Text = $"已绑定{binding.Recipient.Label}。可以发送测试通知检查消息是否送达。";
        if (_active) _testNotification.Focus();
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
        if (binding.Recipient.Kind == QqDestinationKind.Group &&
            !_draftBindings.Any(item => item.Recipient == binding.Recipient))
            _draftGroupGrants.RemoveAll(grant => grant.GroupOpenId == binding.Recipient.OpenId);
        RebuildBindings();
        _feedback.Text="已移除绑定，保存后生效。";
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
    private async Task SyncShortcutMenuAsync()
    {
        if (!_active || _busy || _webhook.IsChecked != true || _baseline is not { ReceivesCommands: true } saved) return;
        var ct = BeginOperation();
        _feedback.Text = "正在同步 QQ 单聊快捷菜单…";
        try
        {
            bool updated = await _plugin.SyncShortcutMenuAsync(saved, ct);
            _feedback.Text = updated ? "已同步 QQ 单聊快捷菜单，可在手机 QQ 私聊打开 SoulLink 菜单。"
                : "QQ 单聊快捷菜单已是最新配置。";
        }
        catch (OperationCanceledException) { _feedback.Text = "快捷菜单同步已停止，可重新同步确认当前状态。"; }
        catch (Exception ex) { _feedback.Text = "同步失败 · " + ErrorText(ex); }
        finally { EndOperation(); }
    }
    private void RefreshGroupMenuState() => _syncGroupMenu.IsEnabled = _groupWebhook.IsChecked == true
        && _baseline is { GroupCommandsEnabled: true } saved && SelectedGroup(saved) != null;

    private QqDestination? SelectedGroup(BotConfig saved)
    {
        if (_bindings.SelectedItem is not ListBoxItem { Tag: NotificationBinding binding }
            || binding.Recipient.Kind != QqDestinationKind.Group
            || !saved.Bindings.Any(item => item.Recipient == binding.Recipient)) return null;
        return binding.Recipient;
    }

    private async Task SyncGroupMenuAsync()
    {
        if (!_active || _busy || _groupWebhook.IsChecked != true || _baseline is not { GroupCommandsEnabled: true } saved
            || SelectedGroup(saved) is not { } group) return;
        var ct = BeginOperation();
        _feedback.Text = "正在同步选中 QQ 群的指令面板…";
        try
        {
            bool updated = await _plugin.SyncGroupPanelAsync(saved, group, ct);
            _feedback.Text = updated ? "已同步选中 QQ 群的指令面板，在群聊中 @机器人 后可选指令。"
                : "选中 QQ 群的指令面板已是最新配置。";
        }
        catch (OperationCanceledException) { _feedback.Text = "群指令面板同步已停止，可重新同步确认当前状态。"; }
        catch (Exception ex) { _feedback.Text = "同步失败 · " + ErrorText(ex); }
        finally { EndOperation(); }
    }
    private void RebuildGrants()
    {
        _grants.Items.Clear();
        foreach(var grant in _draft)
            _grants.Items.Add(GrantItem($"{grant.OpenId} · {GrantTargetLabel(grant.TargetId, grant.TargetUser)}", grant));
    }
    private void LoadGrant()
    {
        if (_grants.SelectedItem is not ListBoxItem {Tag:Grant g}) return;
        _openId.Text=g.OpenId;
        var grantTarget = new BotTargetScope(g.TargetId, g.TargetUser);
        _targets.SelectedItem = _targets.Items.Cast<MessagingTarget>().FirstOrDefault(target => grantTarget.Matches(target.Id, target.User));
        foreach(var (p,check) in _choices) check.IsChecked=g.Permissions.HasFlag(p);
    }
    private void EditGrant()
    {
        var openId=_openId.Text.Trim();
        if (openId.Length is < 1 or > 128 || !openId.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_') ||
            _targets.SelectedItem is not MessagingTarget t)
        { _feedback.Text="请填写有效的 OpenID，并选择已开启远控的会话。"; return; }
        var flags=_choices.Where(p=>p.Value.IsChecked==true).Aggregate(BotPermission.None,(v,p)=>v|p.Key);
        if (t.Id==QuickActionPlan.PrimaryId && flags.HasFlag(BotPermission.Rdp))
        { _feedback.Text="主会话不能执行 RDP 登录或注销，请取消该权限。"; return; }
        _draft.RemoveAll(g=>g.OpenId==openId&&g.TargetId==t.Id);
        _draftOwnerId=_app.Text.Trim();
        _draft.Add(new(openId,t.Id,t.User,flags)); RebuildGrants();
        _feedback.Text="授权已加入草稿，保存后生效。";
    }
    private void RemoveGrant()
    {
        if (_grants.SelectedItem is ListBoxItem {Tag:Grant g})
        { _draft.Remove(g); RebuildGrants(); _feedback.Text="已从草稿移除，保存后生效。"; }
    }
    private sealed record GroupOption(string OpenId, string Label);
    private static string GroupLabel(string openId) => "QQ群 · …" + openId[Math.Max(0,openId.Length-8)..];

    private void RefreshBoundGroups()
    {
        var selected = (_boundGroups.SelectedItem as GroupOption)?.OpenId;
        var options = _draftBindings.Where(binding => binding.Recipient.Kind == QqDestinationKind.Group)
            .Select(binding => binding.Recipient.OpenId).Distinct(StringComparer.Ordinal)
            .Select(id => new GroupOption(id, GroupLabel(id))).ToArray();
        _boundGroups.ItemsSource=options;
        _boundGroups.SelectedItem=options.FirstOrDefault(group=>group.OpenId==selected) ?? options.FirstOrDefault();
        RebuildGroupGrants();
    }
    private void RebuildGroupGrants()
    {
        _groupGrants.Items.Clear();
        foreach (var grant in _draftGroupGrants)
            _groupGrants.Items.Add(GrantItem($"{GroupLabel(grant.GroupOpenId)} · {grant.MemberOpenId} · {GrantTargetLabel(grant.TargetId, grant.TargetUser)}", grant));
    }

    private string GrantTargetLabel(string id, string user)
    {
        var scope = new BotTargetScope(id, user);
        var target = _availableTargets.FirstOrDefault(item => scope.Matches(item.Id, item.User));
        if (target == null) return $"{id}（会话不可用）";
        if (_scopeMode.SelectedIndex == 1 &&
            (_scopeTarget.SelectedItem is not MessagingTarget selected || !scope.Matches(selected.Id, selected.User)))
            return $"{target.Name}（超出使用范围）";
        return target.Name;
    }
    private void LoadGroupGrant()
    {
        if (_groupGrants.SelectedItem is not ListBoxItem { Tag:GroupRdpGrant grant }) return;
        _boundGroups.SelectedItem=_boundGroups.Items.Cast<GroupOption>().FirstOrDefault(group=>group.OpenId==grant.GroupOpenId);
        var grantTarget = new BotTargetScope(grant.TargetId, grant.TargetUser);
        _groupTargets.SelectedItem = _groupTargets.Items.Cast<MessagingTarget>()
            .FirstOrDefault(target => grantTarget.Matches(target.Id, target.User));
        _groupMember.Text=grant.MemberOpenId;
    }
    private void EditGroupGrant()
    {
        var member = _groupMember.Text.Trim();
        if (_boundGroups.SelectedItem is not GroupOption group || !QqTransport.ValidOpenId(member) ||
            _groupTargets.SelectedItem is not MessagingTarget target)
        { _feedback.Text="请选择已绑定的 QQ 群、群成员 OpenID 和一个 RDP 会话。"; return; }
        _draftGroupGrants.RemoveAll(grant => grant.GroupOpenId==group.OpenId && grant.MemberOpenId==member && grant.TargetId==target.Id);
        _draftGroupGrants.Add(new(group.OpenId,member,target.Id,target.User));
        _draftOwnerId=_app.Text.Trim();
        RebuildGroupGrants();
        _feedback.Text="群成员授权已加入草稿，保存后生效。";
    }
    private void RemoveGroupGrant()
    {
        if (_groupGrants.SelectedItem is not ListBoxItem { Tag:GroupRdpGrant grant }) return;
        _draftGroupGrants.Remove(grant);
        RebuildGroupGrants();
        _feedback.Text="群成员授权已从草稿移除，保存后生效。";
    }
    private async Task SaveAsync()
    {
        if (_busy || !ReadCredentials(out var id, out var secret) || !ReadBotOptions(out var nickname, out var scope) ||
            !ReadPort(out var port)) return;
        bool webhook=_webhook.IsChecked==true;
        bool groupWebhook=_groupWebhook.IsChecked==true;
        _busy=true; _panel.IsEnabled=false;
        try
        {
            await _plugin.SaveAsync(id,secret,port,webhook,_draft.ToArray(),_draftBindings.ToArray(),
                groupWebhook,_draftGroupGrants.ToArray(),_baseline,nickname,scope);
            RefreshBots(id); _feedback.Text="已保存。";
        }
        catch(Exception ex) { _feedback.Text=ex is ArgumentException or InvalidOperationException?ex.Message:"保存失败 · "+ex.GetType().Name; }
        finally { _panel.IsEnabled=true; _busy=false; }
    }

    private bool ReadBotOptions(out string? nickname, out BotTargetScope? scope, bool focusField = true)
    {
        var name = _nickname.Text.Trim();
        nickname = name.Length == 0 ? null : name;
        scope = null;
        if (name.Length > 64 || name.Any(char.IsControl))
        {
            _feedback.Text = "请填写最多 64 字且不含控制字符的机器人昵称。";
            if (focusField)
            {
                _botSettingsExpander.IsExpanded = true;
                _nickname.Focus();
            }
            return false;
        }
        if (_scopeMode.SelectedIndex == 0) return true;
        if (_scopeMode.SelectedIndex == 1 && _scopeTarget.SelectedItem is MessagingTarget target)
        {
            var selected = new BotTargetScope(target.Id, target.User);
            if (ScopeIsAvailable(selected))
            {
                scope = selected;
                return true;
            }
        }
        _feedback.Text = "请选择一个仍可使用的指定会话。";
        if (focusField)
        {
            _botSettingsExpander.IsExpanded = true;
            _scopeTarget.Focus();
        }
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
        if (!parsed || port is < 1024 or > 65535)
            _feedback.Text = "请在高级设置中填写 1024–65535 范围内的本机端口。";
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
        try { await _plugin.RemoveAsync(id,_baseline); RefreshBots(null); }
        catch(Exception ex) { _feedback.Text="删除失败 · "+ex.GetType().Name; }
        finally { _panel.IsEnabled=true; _busy=false; }
    }
}
