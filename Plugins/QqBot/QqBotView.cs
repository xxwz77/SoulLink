using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SoulLink.Services;

namespace SoulLink.Plugins.QqBot;

internal sealed class QqBotView : UserControl
{
    private readonly QqBotPlugin _plugin;
    private readonly StackPanel _panel = new() { MaxWidth=820, HorizontalAlignment=HorizontalAlignment.Left };
    private readonly ComboBox _bots=new(), _targets=new();
    private readonly TextBox _app=new(), _port=new(), _openId=new();
    private readonly PasswordBox _secret=new();
    private readonly TextBlock _status=Label(""), _feedback=Label("");
    private readonly ListBox _grants=new() { MaxHeight=160 };
    private readonly Dictionary<BotPermission,CheckBox> _choices=[];
    private readonly List<Grant> _draft=[];
    private BotConfig? _baseline;
    private bool _loading, _active, _busy;
    private Tutorial? _tutorial;
    private string? SelectedId => _bots.SelectedItem as string;

    internal QqBotView(QqBotPlugin plugin)
    {
        _plugin=plugin;
        Content=new ScrollViewer{ Content=_panel, VerticalScrollBarVisibility=ScrollBarVisibility.Auto, Padding=new Thickness(12) };
        var bar=Row(_bots,Button("新增机器人",(_,_)=>NewBot()),Button("配置教程",(_,_)=>OpenTutorial()));
        _panel.Children.Add(bar);
        _panel.Children.Add(_status);
        Field("AppID",_app);
        Field("AppSecret",_secret);
        _secret.ToolTip="编辑已有机器人时，留空可沿用已保存的凭据";
        Field("回调监听端口（本机）",_port);
        Field("已授权的用户和会话",_grants);
        Field("用户 OpenID（在 QQ 私聊发送「我的ID」获取）",_openId);
        Field("绑定会话",_targets);
        _targets.DisplayMemberPath="Name";
        var permissions=new WrapPanel();
        foreach(var (p,title) in new[]{(BotPermission.Screenshot,"请求截图"),(BotPermission.Actions,"执行快捷动作"),
            (BotPermission.Rdp,"启动和注销 RDP"),(BotPermission.Notifications,"接收订阅通知"),(BotPermission.FlowPictures,"接收自动化截图")})
        {
            var check=new CheckBox{Content=title,Margin=new Thickness(0,3,14,3)};
            _choices[p]=check; permissions.Children.Add(check);
        }
        _panel.Children.Add(permissions);
        _panel.Children.Add(Row(Button("加入或更新授权",(_,_)=>EditGrant()),Button("移除选中授权",(_,_)=>RemoveGrant())));
        _panel.Children.Add(Row(Button("保存",async (_,_)=>await SaveAsync()),Button("删除此机器人",async (_,_)=>await DeleteAsync())));
        _panel.Children.Add(_feedback);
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
    private void Field(string text,Control input)
    {
        _panel.Children.Add(Label(text)); input.MinWidth=280;
        input.HorizontalAlignment=HorizontalAlignment.Stretch; _panel.Children.Add(input);
    }
    internal void SetActive(bool active)
    {
        if (_active==active) return;
        _active=active;
        if (active) { _plugin.Changed+=RefreshStatus; RefreshStatus(); }
        else { _plugin.Changed-=RefreshStatus; _tutorial?.Close(); _tutorial=null; }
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
        _app.Text=id??""; _app.IsReadOnly=id!=null; _secret.Clear();
        var used=_plugin.Bots.Select(b=>b.Config.Port).ToHashSet();
        _port.Text=(bot?.Config.Port??Enumerable.Range(18450,1024).FirstOrDefault(p=>!used.Contains(p))).ToString();
        _targets.ItemsSource=ModuleMessaging.Targets(); _targets.SelectedIndex=-1;
        _openId.Clear(); foreach(var c in _choices.Values) c.IsChecked=false;
        _draft.Clear(); if (bot!=null) _draft.AddRange(bot.Config.Grants);
        RebuildGrants(); RefreshStatus(); _feedback.Text="";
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
        if (!int.TryParse(_port.Text,out int port)) { _feedback.Text="请输入有效端口。"; return; }
        _busy=true; _panel.IsEnabled=false;
        try
        {
            await _plugin.SaveAsync(id,_secret.Password.Trim(),port,_draft.ToArray(),_baseline);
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
        _tutorial=new Tutorial(){Owner=Window.GetWindow(this)};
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
    internal Tutorial()
    {
        _slides=[
            ("取得机器人凭据","QQ 开放平台  →  机器人  →  开发管理","创建或选取你的机器人。将 AppID 和 AppSecret 填入 SoulLink，然后保存。"),
            ("设置回调与事件","QQ 开放平台  →  回调配置  →  单聊消息事件","在 QQ 开放平台填写该机器人的回调地址，再订阅单聊消息事件。"),
            ("绑定用户和会话","QQ 私聊发送「我的ID」  →  复制 OpenID","在 QQ 中添加该机器人。在 SoulLink 粘贴机器人回复的 OpenID，选择目标会话与权限，点击「加入或更新授权」和「保存」。"),
            ("验证菜单与通知","菜单  →  截图 会话名","在 QQ 私聊先发送「菜单」。发送自动化截图时，勾选「接收自动化截图」并在流程中加入「发送 QQ 截图」。主动订阅消息还需要启用「消息订阅」并开启相应规则。")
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
        string sample=index switch { 0=>"AppID   10203040     AppSecret   ••••••••", 1=>"回调地址   ☑ 单聊消息事件",
            2=>"演示用户   →   测试会话   ☑ 请求截图", _=>"截图 测试会话" };
        _field.BeginAnimation(TextBlock.TextProperty,null);
        _field.Text=sample;
        _result.Text=index switch{0=>"保存凭据",1=>"验证回调",2=>"保存授权",_=>"收到截图"};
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
