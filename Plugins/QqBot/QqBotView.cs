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
    private readonly ComboBox _bots=new(), _targets=new();
    private readonly TextBox _app=new(), _port=new(), _openId=new(), _confirmationCode=new() { MaxLength=8 },
        _notificationAccount=new() { MaxLength=128 };
    private readonly PasswordBox _secret=new();
    private readonly CheckBox _webhook=new() { Content="启用 QQ 私聊指令（Webhook）", Margin=new Thickness(0,12,0,4) };
    private readonly TextBlock _status=Label(""), _feedback=Label("");
    private readonly ListBox _grants=new() { MaxHeight=160 }, _bindings=new() { MaxHeight=160 };
    private readonly Dictionary<BotPermission,CheckBox> _choices=[];
    private readonly List<Grant> _draft=[];
    private readonly List<NotificationBinding> _draftBindings=[];
    private readonly Button _cancelOperation;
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
        _editor.Children.Add(Row(Button("测试选中接收方",async (_,_)=>await TestAsync()),
            Button("移除选中绑定",(_,_)=>RemoveBinding())));
        _editor.Children.Add(_webhook);
        _editor.Children.Add(_interactive);
        Field(_interactive,"回调监听端口（本机）",_port);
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
        _editor.Children.Add(Row(Button("保存",async (_,_)=>await SaveAsync()),Button("删除此机器人",async (_,_)=>await DeleteAsync())));
        _panel.Children.Add(_feedback);
        Field(_confirmation,"QQ 回复的确认码",_confirmationCode);
        _confirmation.Children.Add(Row(Button("确认通知接收方",(_,_)=>ConfirmBinding())));
        _confirmationCode.KeyDown+=(_,e)=>{ if (e.Key==Key.Enter) { ConfirmBinding(); e.Handled=true; } };
        _panel.Children.Add(_confirmation);
        _cancelOperation=Button("取消",(_,_)=>CancelOperation());
        _cancelOperation.Visibility=Visibility.Collapsed;
        _panel.Children.Add(Row(_cancelOperation));
        _webhook.Checked+=(_,_)=>_interactive.Visibility=Visibility.Visible;
        _webhook.Unchecked+=(_,_)=>_interactive.Visibility=Visibility.Collapsed;
        _app.TextChanged+=(_,_)=>ClearBindingsForChangedApp();
        _bots.SelectionChanged+=(_,_)=>{ if (!_loading) LoadBot(SelectedId); };
        _grants.SelectionChanged+=(_,_)=>LoadGrant();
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
        var used=_plugin.Bots.Where(b=>b.Config.ReceivesCommands).Select(b=>b.Config.Port).ToHashSet();
        _port.Text=(bot?.Config.Port??Enumerable.Range(18450,1024).FirstOrDefault(p=>!used.Contains(p))).ToString();
        _webhook.IsChecked=bot?.Config.ReceivesCommands==true;
        _interactive.Visibility=_webhook.IsChecked==true?Visibility.Visible:Visibility.Collapsed;
        _targets.ItemsSource=ModuleMessaging.Targets(); _targets.SelectedIndex=-1;
        _openId.Clear(); foreach(var c in _choices.Values) c.IsChecked=false;
        _draft.Clear(); if (bot!=null) _draft.AddRange(bot.Config.Grants);
        _draftBindings.Clear(); if (bot!=null) _draftBindings.AddRange(bot.Config.Bindings);
        _notificationAccount.Clear();
        RebuildBindings(); RebuildGrants(); RefreshStatus(); _feedback.Text="";
    }
    private void ClearBindingsForChangedApp()
    {
        if (_draftOwnerId == null || _draftOwnerId == _app.Text.Trim()) return;
        _draftOwnerId=null;
        _draftBindings.Clear();
        _draft.Clear();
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
    private async Task SaveAsync()
    {
        if (_busy) return;
        var id=_app.Text.Trim();
        if (SelectedId==null && _plugin.Bots.Any(b=>b.Config.AppId==id))
        { _feedback.Text="此 AppID 已存在，请在上方选择后编辑。"; return; }
        bool webhook=_webhook.IsChecked==true;
        if (!int.TryParse(_port.Text,out int port) && webhook) { _feedback.Text="请输入有效端口。"; return; }
        _busy=true; _panel.IsEnabled=false;
        try
        {
            await _plugin.SaveAsync(id,_secret.Password.Trim(),port,webhook,_draft.ToArray(),_draftBindings.ToArray(),_baseline);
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
            ("配置 QQ 私聊指令",$"公网 HTTPS 回调  →  127.0.0.1:{port}/qqbot/","需要 QQ 菜单、截图或快捷动作时，启用 QQ 私聊指令。在开放平台配置你自己的 HTTPS 回调并订阅单聊事件，反代保留正文和签名头，上游 Host 设置为本机监听地址。私聊发送「我的ID」获取 OpenID，再在桌面逐项授予会话权限。")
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
            2=>"SoulLink QQ 测试通知", _=>"菜单   →   截图 测试会话" };
        _field.BeginAnimation(TextBlock.TextProperty,null);
        _field.Text=sample;
        _result.Text=index switch{0=>"填入凭据",1=>"确认接收方",2=>"收到通知",_=>"收到截图"};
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
