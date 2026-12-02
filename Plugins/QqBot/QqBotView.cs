using System.Windows;
using System.IO;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Net.Http;
using SoulLink.Services;

namespace SoulLink.Plugins.QqBot;

internal sealed class QqBotView : UserControl
{
    private readonly QqBotPlugin _plugin;
    private readonly StackPanel _panel = new() { MaxWidth=820, HorizontalAlignment=HorizontalAlignment.Left };
    private readonly StackPanel _editor = new(), _interactive = new(), _confirmation = new() { Visibility=Visibility.Collapsed };
    private readonly StackPanel _callbackSettings = new(), _groupInteractive = new();
    private readonly ComboBox _bots=new(), _targets=new();
    private readonly ComboBox _boundGroups=new(), _groupTargets=new();
    private readonly TextBox _app=new(), _port=new(), _openId=new(), _confirmationCode=new() { MaxLength=8 },
        _notificationAccount=new() { MaxLength=128 };
    private readonly PasswordBox _secret=new();
    private readonly CheckBox _webhook=new() { Content="启用 QQ 私聊指令（Webhook）", Margin=new Thickness(0,12,0,4) };
    private readonly CheckBox _groupWebhook=new() { Content="启用 QQ 群聊指令（Webhook）", Margin=new Thickness(0,4,0,4) };
    private readonly TextBox _groupMember=new() { MaxLength=256 };
    private readonly TextBlock _status=Label(""), _feedback=Label("");
    private readonly ListBox _grants=new() { MaxHeight=160 }, _bindings=new() { MaxHeight=160 };
    private readonly ListBox _groupGrants=new() { MaxHeight=160 };
    private readonly Dictionary<BotPermission,CheckBox> _choices=[];
    private readonly List<Grant> _draft=[];
    private readonly List<NotificationBinding> _draftBindings=[];
    private readonly List<GroupRdpGrant> _draftGroupGrants=[];
    private readonly Button _cancelOperation, _syncShortcutMenu, _syncGroupMenu;
    private CancellationTokenSource? _operation;
    private (QqBindingProof Proof, string AccountFilter)? _pending;
    private IInputElement? _previousFocus;
    private BotConfig? _baseline;
    private string? _draftOwnerId;
    private bool _loading, _active, _busy;
    private Tutorial? _tutorial;
    private string? SelectedId => _bots.SelectedItem as string;

    internal QqBotView(QqBotPlugin plugin)
    {
        _plugin=plugin;
        Content=new ScrollViewer{ Content=_panel, VerticalScrollBarVisibility=ScrollBarVisibility.Auto, Padding=new Thickness(12) };
        _panel.Children.Add(_editor);
        var bar=Row(_bots,Button("新增机器人",(_,_)=>NewBot()),Button("配置教程",(_,_)=>OpenTutorial()));
        _editor.Children.Add(bar);
        _editor.Children.Add(_status);
        Field(_editor,"AppID",_app);
        Field(_editor,"AppSecret",_secret);
        _secret.ToolTip="编辑已有机器人时，留空可沿用已保存的凭据";
        Field(_editor,"通知账号筛选（填 Windows 用户名，留空接收本登录账号的全部订阅）",_notificationAccount);
        _editor.Children.Add(Row(Button("绑定 QQ 私聊",async (_,_)=>await BindAsync(QqDestinationKind.Personal)),
            Button("绑定 QQ 群",async (_,_)=>await BindAsync(QqDestinationKind.Group))));
        Field(_editor,"QQ 通知接收方",_bindings);
        _syncGroupMenu=Button("为选中群同步指令面板",async (_,_)=>await SyncGroupMenuAsync());
        _syncGroupMenu.ToolTip="先保存已验证的 QQ 群绑定，并启用 QQ 群聊指令。面板只对选中群生效。";
        ToolTipService.SetShowOnDisabled(_syncGroupMenu,true);
        _editor.Children.Add(Row(Button("测试选中接收方",async (_,_)=>await TestAsync()),
            Button("移除选中绑定",(_,_)=>RemoveBinding()),_syncGroupMenu));
        _editor.Children.Add(_webhook);
        _editor.Children.Add(_groupWebhook);
        _editor.Children.Add(_callbackSettings);
        Field(_callbackSettings,"回调监听端口（本机）",_port);
        _editor.Children.Add(_interactive);
        _syncShortcutMenu=Button("同步 QQ 快捷菜单",async (_,_)=>await SyncShortcutMenuAsync());
        _syncShortcutMenu.ToolTip="先启用并保存私聊指令。同步将加入所有用户可见的 QQ 单聊菜单。";
        ToolTipService.SetShowOnDisabled(_syncShortcutMenu,true);
        _interactive.Children.Add(Row(_syncShortcutMenu));
        Field(_interactive,"已授权的用户和会话",_grants);
        Field(_interactive,"用户 OpenID（在 QQ 私聊发送「我的ID」获取）",_openId);
        Field(_interactive,"绑定会话",_targets);
        _targets.DisplayMemberPath="Name";
        var permissions=new WrapPanel();
        foreach(var (p,title) in new[]{(BotPermission.Screenshot,"请求截图"),(BotPermission.Actions,"执行快捷动作"),
            (BotPermission.Rdp,"启动和注销 RDP"),(BotPermission.Notifications,"接收订阅通知"),(BotPermission.FlowPictures,"接收自动化截图")})
        {
            var check=new CheckBox{Content=title,Margin=new Thickness(0,3,14,3)};
            _choices[p]=check; permissions.Children.Add(check);
        }
        _interactive.Children.Add(permissions);
        _interactive.Children.Add(Row(Button("加入或更新授权",(_,_)=>EditGrant()),Button("移除选中授权",(_,_)=>RemoveGrant())));
        _editor.Children.Add(_groupInteractive);
        _groupInteractive.Children.Add(Label("群聊指令及回复对群成员可见。在 QQ 开放平台订阅群聊 @ 消息，使用私聊时另外订阅私聊消息。先绑定该群，再让成员在该群 @ 机器人发送「我的ID」，用返回的群内成员 OpenID 添加授权。主会话不能通过 RDP 启动或注销。"));
        Field(_groupInteractive,"已绑定的 QQ 群",_boundGroups);
        _boundGroups.DisplayMemberPath=nameof(GroupOption.Label);
        Field(_groupInteractive,"群内成员 OpenID",_groupMember);
        Field(_groupInteractive,"允许启动或注销的 RDP 会话",_groupTargets);
        _groupTargets.DisplayMemberPath=nameof(MessagingTarget.Name);
        _groupInteractive.Children.Add(Row(Button("加入或更新群成员授权",(_,_)=>EditGroupGrant()),
            Button("移除选中群成员授权",(_,_)=>RemoveGroupGrant())));
        Field(_groupInteractive,"已授权的群成员和会话",_groupGrants);
        _editor.Children.Add(Row(Button("保存",async (_,_)=>await SaveAsync()),Button("删除此机器人",async (_,_)=>await DeleteAsync())));
        _panel.Children.Add(_feedback);
        Field(_confirmation,"QQ 回复的确认码",_confirmationCode);
        _confirmation.Children.Add(Row(Button("确认通知接收方",(_,_)=>ConfirmBinding())));
        _confirmationCode.KeyDown+=(_,e)=>{ if (e.Key==Key.Enter) { ConfirmBinding(); e.Handled=true; } };
        _panel.Children.Add(_confirmation);
        _cancelOperation=Button("取消",(_,_)=>CancelOperation());
        _cancelOperation.Visibility=Visibility.Collapsed;
        _panel.Children.Add(Row(_cancelOperation));
        _webhook.Checked+=(_,_)=>RefreshInteractiveControls();
        _webhook.Unchecked+=(_,_)=>RefreshInteractiveControls();
        _groupWebhook.Checked+=(_,_)=>RefreshInteractiveControls();
        _groupWebhook.Unchecked+=(_,_)=>RefreshInteractiveControls();
        _app.TextChanged+=(_,_)=>ClearBindingsForChangedApp();
        _bots.SelectionChanged+=(_,_)=>{ if (!_loading) LoadBot(SelectedId); };
        _grants.SelectionChanged+=(_,_)=>LoadGrant();
        _groupGrants.SelectionChanged+=(_,_)=>LoadGroupGrant();
        _bindings.SelectionChanged+=(_,_)=>RefreshGroupMenuState();
        RefreshBots(null);
    }
    private static TextBlock Label(string text) => new(){Text=text,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,5,0,3)};
    private static Button Button(string text,RoutedEventHandler clicked)
    {
        var b=new Button{Content=text,Margin=new Thickness(0,4,8,4),Padding=new Thickness(10,5,10,5)};
        b.Click+=clicked; return b;
    }
    private static WrapPanel Row(params FrameworkElement[] items)
    { var row=new WrapPanel(); foreach(var item in items) row.Children.Add(item); return row; }
    private static void Field(Panel panel,string text,Control input)
    {
        var label=Label(text);
        panel.Children.Add(label); input.MinWidth=280;
        AutomationProperties.SetLabeledBy(input,label);
        input.HorizontalAlignment=HorizontalAlignment.Stretch; panel.Children.Add(input);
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
        else { _plugin.Changed-=RefreshStatus; CancelOperation(); _tutorial?.Close(); _tutorial=null; }
    }
    private void RefreshStatus()
    {
        var bot=_plugin.Bots.FirstOrDefault(b=>b.Config.AppId==SelectedId);
        _status.Text=bot?.Status ?? "";
    }
    private void RefreshBots(string? select)
    {
        _loading=true;
        var ids=_plugin.Bots.Select(b=>b.Config.AppId).ToArray();
        _bots.ItemsSource=ids;
        _bots.SelectedItem=select??ids.FirstOrDefault();
        _loading=false;
        LoadBot(SelectedId);
    }
    private void NewBot() { _bots.SelectedIndex=-1; LoadBot(null); _app.Focus(); }
    private void LoadBot(string? id)
    {
        var bot=_plugin.Bots.FirstOrDefault(b=>b.Config.AppId==id);
        _baseline=bot?.Config;
        _draftOwnerId=null;
        _app.Text=id??""; _app.IsReadOnly=id!=null; _secret.Clear();
        var used=_plugin.Bots.Where(b=>b.Config.UsesWebhook).Select(b=>b.Config.Port).ToHashSet();
        _port.Text=(bot?.Config.Port??Enumerable.Range(18450,1024).FirstOrDefault(p=>!used.Contains(p))).ToString();
        _webhook.IsChecked=bot?.Config.ReceivesCommands==true;
        _groupWebhook.IsChecked=bot?.Config.GroupCommandsEnabled==true;
        RefreshInteractiveControls();
        var targets=ModuleMessaging.Targets();
        _targets.ItemsSource=targets; _targets.SelectedIndex=-1;
        _groupTargets.ItemsSource=targets.Where(t=>t.Id!=QuickActionPlan.PrimaryId).ToArray();
        _groupTargets.SelectedIndex=-1; _groupMember.Clear();
        _openId.Clear(); foreach(var c in _choices.Values) c.IsChecked=false;
        _draft.Clear(); if (bot!=null) _draft.AddRange(bot.Config.Grants);
        _draftBindings.Clear(); if (bot!=null) _draftBindings.AddRange(bot.Config.Bindings);
        _draftGroupGrants.Clear(); if (bot!=null) _draftGroupGrants.AddRange(bot.Config.GroupGrants);
        _notificationAccount.Clear();
        RebuildBindings(); RebuildGrants(); RefreshStatus(); _feedback.Text="";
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
        _bindings.Items.Clear();
        foreach (var binding in _draftBindings)
        {
            var account=AccountDescription(binding.AccountFilter);
            var id=binding.Recipient.OpenId;
            var item=new ListBoxItem{Tag=binding,Content=$"{binding.Recipient.Label} · …{id[Math.Max(0,id.Length-8)..]} · {account}"};
            _bindings.Items.Add(item);
            if (binding==select) _bindings.SelectedItem=item;
        }
        RefreshBoundGroups();
        RefreshGroupMenuState();
    }
    private static string AccountDescription(string account) => account.Length==0?"本登录账号的全部订阅":$"「{account}」的订阅";
    private CancellationToken BeginOperation()
    {
        _operation=new();
        _busy=true;
        _previousFocus=Keyboard.FocusedElement;
        _editor.IsEnabled=false;
        _cancelOperation.Visibility=Visibility.Visible;
        _feedback.BringIntoView();
        _cancelOperation.Focus();
        return _operation.Token;
    }
    private void EndOperation()
    {
        _pending=null;
        _operation?.Dispose();
        _operation=null;
        _busy=false;
        _editor.IsEnabled=true;
        _confirmation.Visibility=Visibility.Collapsed;
        _confirmationCode.Clear();
        _cancelOperation.Visibility=Visibility.Collapsed;
        if (_active && _previousFocus is { } previous) Keyboard.Focus(previous);
        _previousFocus=null;
    }
    private void CancelOperation()
    {
        if (_pending!=null)
        {
            EndOperation();
            _feedback.Text="已取消绑定。";
        }
        else _operation?.Cancel();
    }
    private async Task BindAsync(QqDestinationKind kind)
    {
        if (_busy) return;
        var account=_notificationAccount.Text.Trim();
        if (account.Any(char.IsControl)) { _feedback.Text="请输入单行 Windows 用户名。"; return; }
        var id=_app.Text.Trim();
        var ct=BeginOperation();
        _feedback.Text="正在连接 QQ 网关…";
        try
        {
            var proof=await _plugin.BindRecipientAsync(id,_secret.Password.Trim(),_baseline,kind,code=>
            {
                Dispatcher.InvokeAsync(()=>
                {
                    if (ct.IsCancellationRequested || _operation?.Token!=ct || _pending!=null) return;
                    _feedback.Text=kind==QqDestinationKind.Personal
                        ? $"请在 60 秒内用手机 QQ 私聊机器人，发送验证码 {code}。"
                        : $"请在 60 秒内到目标群 @机器人，发送验证码 {code}。";
                });
            },ct);
            ct.ThrowIfCancellationRequested();
            _pending=(proof,account);
            _feedback.Text=kind==QqDestinationKind.Personal
                ? $"请从目标私聊读取机器人回复的确认码，在 2 分钟内填入。此私聊将接收{AccountDescription(account)}。"
                : $"请从目标群读取机器人回复的确认码，在 2 分钟内填入。群成员将看到{AccountDescription(account)}。";
            _confirmation.Visibility=Visibility.Visible;
            _confirmationCode.Focus();
        }
        catch (OperationCanceledException) { EndOperation(); _feedback.Text="已取消绑定。"; }
        catch (Exception ex) { EndOperation(); _feedback.Text="绑定失败 · "+ErrorText(ex); }
    }
    private void ConfirmBinding()
    {
        if (_pending is not { } pending) return;
        var now=DateTimeOffset.UtcNow;
        if (pending.Proof.IsExpired(now)) { EndOperation(); _feedback.Text="确认码已过期，请重新绑定。"; return; }
        if (pending.Proof.Confirm(_confirmationCode.Text.Trim(),now) is not { } recipient)
        { _feedback.Text="确认码不匹配，请核对目标 QQ 对话里机器人的回复。"; return; }
        var binding=new NotificationBinding(recipient,pending.AccountFilter);
        _draftBindings.RemoveAll(b=>b.Recipient==recipient && string.Equals(b.AccountFilter,binding.AccountFilter,StringComparison.OrdinalIgnoreCase));
        _draftBindings.Add(binding);
        _draftOwnerId=_app.Text.Trim();
        EndOperation();
        RebuildBindings(binding);
        _bindings.Focus();
        _feedback.Text="已确认接收方，点击保存后即可接收已启用的订阅通知。";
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
        {
            var target=_targets.Items.Cast<MessagingTarget>().FirstOrDefault(t=>t.Id==grant.TargetId);
            _grants.Items.Add(new ListBoxItem{Tag=grant,Content=grant.OpenId+" · "+(target?.Name??grant.TargetId)});
        }
    }
    private void LoadGrant()
    {
        if (_grants.SelectedItem is not ListBoxItem {Tag:Grant g}) return;
        _openId.Text=g.OpenId;
        _targets.SelectedItem=_targets.Items.Cast<MessagingTarget>().FirstOrDefault(t=>t.Id==g.TargetId);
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
        {
            var target = _groupTargets.Items.Cast<MessagingTarget>().FirstOrDefault(t=>t.Id==grant.TargetId);
            _groupGrants.Items.Add(new ListBoxItem { Tag=grant,
                Content=$"{GroupLabel(grant.GroupOpenId)} · {grant.MemberOpenId} · {target?.Name ?? grant.TargetId}" });
        }
    }
    private void LoadGroupGrant()
    {
        if (_groupGrants.SelectedItem is not ListBoxItem { Tag:GroupRdpGrant grant }) return;
        _boundGroups.SelectedItem=_boundGroups.Items.Cast<GroupOption>().FirstOrDefault(group=>group.OpenId==grant.GroupOpenId);
        _groupTargets.SelectedItem=_groupTargets.Items.Cast<MessagingTarget>().FirstOrDefault(target=>target.Id==grant.TargetId);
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
        if (_busy) return;
        var id=_app.Text.Trim();
        if (SelectedId==null && _plugin.Bots.Any(b=>b.Config.AppId==id))
        { _feedback.Text="此 AppID 已存在，请在上方选择后编辑。"; return; }
        bool webhook=_webhook.IsChecked==true;
        bool groupWebhook=_groupWebhook.IsChecked==true;
        if (!int.TryParse(_port.Text,out int port) && (webhook || groupWebhook)) { _feedback.Text="请输入有效端口。"; return; }
        _busy=true; _panel.IsEnabled=false;
        try
        {
            await _plugin.SaveAsync(id,_secret.Password.Trim(),port,webhook,_draft.ToArray(),_draftBindings.ToArray(),
                groupWebhook,_draftGroupGrants.ToArray(),_baseline);
            RefreshBots(id); _feedback.Text="已保存。";
        }
        catch(Exception ex) { _feedback.Text=ex is ArgumentException or InvalidOperationException?ex.Message:"保存失败 · "+ex.GetType().Name; }
        finally { _panel.IsEnabled=true; _busy=false; }
    }
    private async Task DeleteAsync()
    {
        if (_busy || SelectedId is not {} id || MessageBox.Show("删除机器人 "+id+" 及其会话授权？","删除 QQ 机器人",
            MessageBoxButton.OKCancel,MessageBoxImage.Question)!=MessageBoxResult.OK) return;
        _busy=true; _panel.IsEnabled=false;
        try { await _plugin.RemoveAsync(id,_baseline); RefreshBots(null); }
        catch(Exception ex) { _feedback.Text="删除失败 · "+ex.GetType().Name; }
        finally { _panel.IsEnabled=true; _busy=false; }
    }
    private void OpenTutorial()
    {
        _tutorial?.Close();
        _tutorial=new Tutorial(_port.Text){Owner=Window.GetWindow(this)};
        _tutorial.Show();
    }
}

internal sealed class Tutorial : Window
{
    private readonly TextBlock _step=new(){FontSize=20,FontWeight=FontWeights.SemiBold};
    private readonly TextBlock _example=new(){TextWrapping=TextWrapping.Wrap,FontSize=16,VerticalAlignment=VerticalAlignment.Center};
    private readonly TextBlock _body=new(){TextWrapping=TextWrapping.Wrap,FontSize=15};
    private readonly ProgressBar _progress=new(){Height=4,Minimum=0,Maximum=1};
    private readonly TextBlock _field=new(){VerticalAlignment=VerticalAlignment.Center,FontSize=14,TextTrimming=TextTrimming.CharacterEllipsis};
    private readonly TextBlock _tap=new(){Text="●",FontSize=18,Opacity=0,HorizontalAlignment=HorizontalAlignment.Right};
    private readonly TextBlock _result=new(){VerticalAlignment=VerticalAlignment.Center,FontWeight=FontWeights.SemiBold};
    private readonly Button _play=new();
    private readonly (string Title,string Demo,string Body)[] _slides;
    private int _index;
    private bool _playing;
    internal Tutorial(string port)
    {
        _slides=[
            ("取得机器人凭据","QQ 开放平台  →  机器人  →  开发管理","在 QQ 开放平台创建或选取个人机器人，将 AppID 和 AppSecret 填入 SoulLink。"),
            ("绑定私聊或群聊","发送桌面验证码  →  在桌面填写 QQ 确认码","先在手机 QQ 添加机器人或将它加入群。点击对应绑定按钮，按提示发验证码，再把机器人回复的确认码填回 SoulLink。"),
            ("测试并保存通知","选择接收方  →  测试  →  保存","收到测试通知后点击保存。在「消息订阅」启用要发送的订阅规则，并在 QQ 允许机器人发送主动消息。"),
            ("配置 QQ 私聊指令",$"公网 HTTPS 回调  →  127.0.0.1:{port}/qqbot/","启用私聊指令，在 QQ 开放平台订阅单聊消息事件，并将公网 HTTPS 回调转发至所示本机地址。转发时保留正文和签名头，使用本机监听地址作为上游 Host。用户私聊机器人发送「我的ID」，管理员用返回的 OpenID 添加会话授权并保存。发送「菜单」可查看全部操作指令。"),
            ("同步 QQ 单聊快捷菜单","SoulLink  →  会话状态 · 快捷动作 · 启动/注销 RDP","保存启用私聊的机器人，再点击「同步 QQ 快捷菜单」。在手机 QQ 单聊中点快捷按钮，命令会填进输入框，按发送后执行。RDP 指令会提示选择会话，注销还须确认。菜单对所有单聊用户可见，会话操作仍须授权。"),
            ("同步 QQ 群指令面板","选中已绑定的群  →  同步面板  →  在群里 @机器人","启用并保存 QQ 群聊指令，在 QQ 开放平台订阅群 @机器人消息。选中已绑定并保存的群，点击「为选中群同步指令面板」。在群中 @机器人 选择指令并发送，随后按提示选择会话。注销还须确认。面板只在选中的群生效。")
        ];
        Title="QQ 机器人配置教程"; Width=610; Height=395; MinWidth=465; MinHeight=390;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        var grid=new Grid{Margin=new Thickness(22)};
        foreach(var h in new[]{GridLength.Auto,new GridLength(50),new GridLength(56),new GridLength(1,GridUnitType.Star),GridLength.Auto,GridLength.Auto})
            grid.RowDefinitions.Add(new(){Height=h});
        void Place(UIElement x,int r) { Grid.SetRow(x,r); grid.Children.Add(x); }
        Place(_step,0); Place(_example,1); Place(_body,3); Place(_progress,4);
        var demo=new Grid();
        demo.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
        demo.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        _tap.SetResourceReference(ForegroundProperty,"Accent");
        var field=new Border{BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(6),
            Padding=new Thickness(10,4,10,4),Margin=new Thickness(0,4,10,10),Child=_field};
        field.SetResourceReference(Border.BorderBrushProperty,"StrokeMid");
        demo.Children.Add(field); demo.Children.Add(_tap);
        Grid.SetColumn(_result,1); demo.Children.Add(_result); Place(demo,2);
        var nav=new WrapPanel{Margin=new Thickness(0,12,0,0)};
        var prev=new Button{Content="上一步"}; var next=new Button{Content="下一步"};
        foreach(var b in new[]{prev,_play,next}) {b.Padding=new Thickness(10,4,10,4); b.Margin=new Thickness(0,0,8,0);nav.Children.Add(b);}
        prev.Click+=(_,_)=>ShowStep((_index+_slides.Length-1)%_slides.Length);
        next.Click+=(_,_)=>ShowStep((_index+1)%_slides.Length);
        _play.Click+=(_,_)=>{ _playing=!_playing; ShowStep(_index); };
        Place(nav,5); Content=grid;
        Loaded+=(_,_)=>{ _playing=SystemParameters.ClientAreaAnimation; ShowStep(0); };
        Closed+=(_,_)=>{_playing=false;_progress.BeginAnimation(ProgressBar.ValueProperty,null);};
    }
    private void ShowStep(int index)
    {
        _index=index;
        _progress.BeginAnimation(ProgressBar.ValueProperty,null);
        var slide=_slides[index];
        _step.Text=$"{index+1} / {_slides.Length}   {slide.Title}"; _example.Text=slide.Demo; _body.Text=slide.Body;
        _play.Content=_playing?"暂停演示":"播放演示";
        string sample=index switch { 0=>"AppID   10203040     AppSecret   ••••••••", 1=>"QQ 确认码   90126834",
            2=>"SoulLink QQ 测试通知", 3=>"菜单   →   截图 测试会话", 4=>"会话状态   →   状态", _=>"@机器人   →   启动RDP" };
        _field.BeginAnimation(TextBlock.TextProperty,null);
        _field.Text=sample;
        _result.Text=index switch{0=>"填入凭据",1=>"确认接收方",2=>"收到通知",3=>"收到截图",_=>"按发送"};
        _tap.BeginAnimation(OpacityProperty,null);
        if (!_playing) return;
        var typing=new StringAnimationUsingKeyFrames();
        typing.KeyFrames.Add(new DiscreteStringKeyFrame("",TimeSpan.Zero));
        for(int i=1;i<=sample.Length;i++)
            typing.KeyFrames.Add(new DiscreteStringKeyFrame(sample[..i],TimeSpan.FromMilliseconds(200+i*35)));
        _field.BeginAnimation(TextBlock.TextProperty,typing);
        var click=new DoubleAnimationUsingKeyFrames();
        click.KeyFrames.Add(new LinearDoubleKeyFrame(0,TimeSpan.FromSeconds(1.5)));
        click.KeyFrames.Add(new LinearDoubleKeyFrame(1,TimeSpan.FromSeconds(1.8)));
        click.KeyFrames.Add(new LinearDoubleKeyFrame(0,TimeSpan.FromSeconds(2.6)));
        _tap.BeginAnimation(OpacityProperty,click);
        var animation=new DoubleAnimation(0,1,TimeSpan.FromSeconds(7));
        animation.Completed+=(_,_)=>{ if(_playing && IsVisible && _index==index) ShowStep((index+1)%_slides.Length); };
        _progress.BeginAnimation(ProgressBar.ValueProperty,animation);
    }
}
