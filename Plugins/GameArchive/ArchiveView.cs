using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SoulLink.Services;
using static SoulLink.Services.GameArchiveEngine;

namespace SoulLink.Plugins.GameArchive;

internal sealed partial class ArchiveView : DockPanel
{
    private readonly GameArchivePlugin _plugin;
    private readonly ComboBox _accounts = new() { MinWidth=132, DisplayMemberPath=nameof(Owner.User) };
    private readonly ComboBox _roles = new() { MinWidth=142, IsEditable=true, IsTextSearchEnabled=false,
        ToolTip="输入 UID 新建档案，或选择已导入的角色" };
    private readonly ComboBox _sections = new() { MinWidth=135, DisplayMemberPath="Value", SelectedValuePath="Key" };
    private readonly TextBlock _status = new() { TextWrapping=TextWrapping.Wrap, Margin=new Thickness(5,7,5,9) };
    private readonly TextBlock _summary = new() { TextWrapping=TextWrapping.Wrap, Margin=new Thickness(5,7,5,9) };
    private readonly StackPanel _body = new();
    private readonly TextBox _search = new() { MinWidth=178, ToolTip="按名称、词条或内容搜索" };
    private readonly ListBox _list = new() { Margin=new Thickness(4), Padding=new Thickness(4) };
    private readonly TextBlock _counter = new() { VerticalAlignment=VerticalAlignment.Center };
    private string[] _lines = [];
    private ArchiveFile _file = new();
    private string _published = "";
    private int _epoch;
    private bool _busy, _active;
    private CancellationTokenRegistration _watch;
    private CancellationToken _accountLifetime;
    private Owner Session => _accounts.SelectedItem as Owner ?? throw new InvalidDataException("请先选择会话。");

    private static readonly Dictionary<string,string> Sections = new()
    {
        ["materials"]="材料库存", ["characters"]="角色", ["weapons"]="武器", ["artifacts"]="圣遗物",
        ["calendar"]="日历提醒", ["plan"]="养成计划", ["wishes"]="祈愿分析", ["ugc"]="千星奇域", ["collections"]="收藏与成就",
        ["quests"]="任务", ["challenges"]="挑战", ["todos"]="待办"
    };

    internal ArchiveView(GameArchivePlugin plugin)
    {
        _plugin = plugin;
        Margin = new Thickness(20,12,20,10);
        SetResourceReference(TextBlock.ForegroundProperty,"TextPrimary");
        _status.SetResourceReference(TextBlock.ForegroundProperty,"TextSecondary");
        _list.SetResourceReference(Control.ForegroundProperty,"TextPrimary");
        _list.SetResourceReference(Control.BackgroundProperty,"OverviewAccountsCard");
        VirtualizingPanel.SetIsVirtualizing(_list,true);
        VirtualizingPanel.SetVirtualizationMode(_list,VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(_list,ScrollUnit.Pixel);
        ScrollViewer.SetCanContentScroll(_list,true);
        ScrollViewer.SetHorizontalScrollBarVisibility(_list,ScrollBarVisibility.Disabled);
        _list.HorizontalContentAlignment=HorizontalAlignment.Stretch;
        var label=new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty,new System.Windows.Data.Binding());
        label.SetValue(TextBlock.TextWrappingProperty,TextWrapping.Wrap);
        _list.ItemTemplate=new DataTemplate { VisualTree=label };
        var top = new StackPanel();
        top.Children.Add(new TextBlock{ Text="游戏档案", Margin=new Thickness(4,2,4,10),
            FontSize=23, FontWeight=FontWeights.Bold });
        top.Children.Add(Line(CaptionText("会话"),_accounts,CaptionText("角色 UID"),_roles,
            ActionButton("打开 / 新建",OpenRoleAsync),ActionButton("导入 GOOD / UIGF",ImportAsync),
            ActionButton("刷新",()=>ReloadAsync(_file.Data.Uid))));
        top.Children.Add(_summary);
        top.Children.Add(Line(ActionButton("设为背包来源",()=>ChangeSourceAsync(true)),
            ActionButton("恢复 BGI 来源",()=>ChangeSourceAsync(false)),
            ActionButton("导出 GOOD",()=>ExportAsync("GOOD")),ActionButton("导出 UIGF",()=>ExportAsync("UIGF")),
            ActionButton("导出计划",()=>ExportAsync("计划")),ActionButton("导入计划",ImportPlanAsync),
            ActionButton("删除此档案",DeleteAsync)));
        _sections.ItemsSource=Sections;
        _sections.SelectedIndex=0;
        top.Children.Add(Line(_sections,CaptionText("搜索"),_search,_counter));
        top.Children.Add(_body);
        top.Children.Add(_status);
        var scroll = new ScrollViewer { Content=top, VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled };
        SizeChanged+=(_,e)=>scroll.MaxHeight=Math.Max(125,e.NewSize.Height*0.68);
        SetDock(scroll,Dock.Top);
        Children.Add(scroll);
        Children.Add(_list);
        _accounts.SelectionChanged+=async (_,_)=>{
            if (_busy || !_active) return;
            Forget();
            await Execute(()=>ReloadAsync(""));
        };
        _roles.SelectionChanged+=async (_,_)=>{
            if (!_busy && _active && _roles.SelectedItem is string uid)
                await Execute(()=>ReloadAsync(uid));
        };
        _sections.SelectionChanged+=async (_,_)=>{if (!_busy && _active) await Execute(RenderAsync);};
        _search.TextChanged+=(_,_)=>FilterLines();
    }

    private static TextBlock CaptionText(string text) => new() { Text=text,VerticalAlignment=VerticalAlignment.Center };
    private static WrapPanel Line(params UIElement[] items)
    {
        var line=new WrapPanel();
        foreach(var item in items)
        {
            if(item is FrameworkElement control) control.Margin=new Thickness(4,3,4,3);
            line.Children.Add(item);
        }
        return line;
    }
    private void Add(params UIElement[] items) => _body.Children.Add(Line(items));
    private Button ActionButton(string text, Func<Task> onClick)
    {
        var button = new Button { Content=text, Padding=new Thickness(12,5,12,5) };
        button.Click+=async (_,_)=>await Execute(onClick);
        return button;
    }
    private void ShowRows(IEnumerable<string> lines)
    {
        _lines=lines.ToArray();
        FilterLines();
    }
    private void FilterLines()
    {
        string q=_search.Text.Trim();
        var visible=q.Length==0?_lines:_lines.Where(s=>s.Contains(q,StringComparison.OrdinalIgnoreCase)).ToArray();
        _counter.Text=$"{visible.Length:N0} / {_lines.Length:N0} 条";
        _list.ItemsSource=visible;
    }
    private void Forget()
    {
        _file=new();
        _published="";
        _summary.Text="";
        _status.Text="";
        _roles.ItemsSource=null;
        _roles.Text="";
        _body.Children.Clear();
        _search.Clear();
        ShowRows([]);
    }
    internal void SetActive(bool active)
    {
        if (active==_active) return;
        _active=active;
        ++_epoch;
        _watch.Dispose();
        _busy=true;
        Forget();
        _accounts.ItemsSource=null;
        _busy=false;
        if (!active) return;
        _=Execute(async ()=>
        {
            _accountLifetime=ModuleMessaging.AccountLifetime;
            var epoch=_epoch;
            _watch=_accountLifetime.Register(()=>Dispatcher.InvokeAsync(()=>
            {
                if (_epoch==epoch) SetActive(false);
            }));
            var profile=ModuleMessaging.ProfileKey;
            var options=AccountScope.Accounts().Where(x=>!string.IsNullOrWhiteSpace(x.UserName))
                .Select(x=>new Owner(profile,x.Id,x.UserName)).ToArray();
            _accounts.ItemsSource=options;
            if(options.Length==0) { _status.Text="请先配置可管理的会话。"; return; }
            _accounts.SelectedIndex=0;
            await ReloadAsync("");
        });
    }

    private async Task Execute(Func<Task> action)
    {
        if (_busy || !_active) return;
        int epoch=_epoch;
        _status.Text="";
        _busy=true;
        IsEnabled=false;
        try
        {
            using var lease=_plugin.Lease();
            if (_accounts.SelectedItem is Owner owner) _plugin.Check(owner,_accountLifetime);
            await action();
        }
        catch (Exception ex)
        {
            if(epoch!=_epoch) return;
            if (ex is OperationCanceledException or UnauthorizedAccessException) Forget();
            _status.Text=ex switch {
                OperationCanceledException or UnauthorizedAccessException => "会话或权限已变更，请重新打开游戏档案。",
                InvalidDataException or InvalidOperationException or ArgumentException => ex.Message,
                JsonException => "文件格式无效，请检查导出的 JSON。",
                IOException => "文件读写失败，请检查文件大小、路径和访问权限。",
                _ => "当前操作未完成，请刷新档案后重试。"
            };
        }
        finally
        {
            if(epoch==_epoch) { _busy=false; IsEnabled=true; }
        }
    }

    private (ArchiveStore Store, Action Guard) Context()
    {
        var owner=Session;
        var token=_accountLifetime;
        int epoch=_epoch;
        void Guard()
        {
            if(epoch!=Volatile.Read(ref _epoch)) throw new OperationCanceledException();
            _plugin.Check(owner,token);
        }
        Guard();
        return (new ArchiveStore(AppIdentity.DataDir,owner,Guard),Guard);
    }

    private async Task ReloadAsync(string uid)
    {
        var (store,guard)=Context();
        Forget();
        var (ids,published)=await Task.Run(store.List);
        guard();
        _published=published;
        _roles.ItemsSource=ids;
        if (uid=="") uid=published!=""?published:ids.FirstOrDefault()??"";
        if (uid!="")
        {
            var file=await Task.Run(()=>store.Load(uid));
            guard();
            _file=file;
            _roles.Text=uid;
        }
        await RenderAsync();
    }

    private async Task OpenRoleAsync()
    {
        var uid=_roles.Text.Trim();
        if(!IsUid(uid)) throw new InvalidDataException("请填写 9 或 10 位数字 UID。");
        await ReloadAsync(uid);
    }

    private string RequireRole()
    {
        var uid=_file.Data.Uid;
        if (!IsUid(uid) || _roles.Text.Trim()!=uid)
            throw new InvalidDataException("请先打开要操作的角色 UID。");
        return uid;
    }

    private async Task RenderAsync()
    {
        _body.Children.Clear();
        _search.Clear();
        ShowRows([]);
        var data=_file.Data;
        string source=_published==""?"BGI 扫描":"游戏档案 · "+_published;
        _summary.Text=$"背包来源  {source}";
        if (data.Uid=="")
        {
            _status.Text="选择会话后导入文件。没有身份信息的 GOOD 请先填写 UID。祈愿格式参见 https://uigf.org";
            return;
        }
        string last=_file.Imported?.ToLocalTime().ToString("yyyy-MM-dd HH:mm")??"暂无导入";
        _summary.Text+=$"     正在查看  {data.Uid}     最近导入  {last}     祈愿  {data.Wishes.Count:N0} 条";
        string section=(string)_sections.SelectedValue;
        _status.Text="";
        if (ArchiveCalendar.Due(_file,DateTime.UtcNow) is { Length: >0 } due) _summary.Text+="\n日历提醒  "+due;
        if (section=="calendar") RenderCalendar();
        else if (section is "characters" or "weapons" or "artifacts") await RenderEquipmentAsync(section);
        else if(section is "materials" or "ugc")
        {
            var (_,guard)=Context();
            var lines=await Task.Run(()=>Rows(data,section).OrderBy(x=>x.Name).Select(row=>
                section=="materials"?$"{row.Name}    × {row.Count:N0}     {row.Key}":$"{row.Name}     {row.Detail}").ToArray());
            guard();
            ShowRows(lines);
            if(lines.Length==0) _status.Text=data.Good.ContainsKey(section)?"当前栏目为空。":"尚未导入该栏数据。";
            else if(section=="materials") _status.Text="在背包管理中可按分类查看库存变化、关注物品和计算料理。";
        }
        else RenderPlanning(section);
    }

    private async Task SaveAsync(Action<ArchiveFile> mutate)
    {
        string uid=RequireRole();
        var (store,guard)=Context();
        var file=_file;
        var copy=await Task.Run(file.Copy);
        guard();
        mutate(copy);
        if(copy.Data.Uid!=uid) throw new InvalidDataException("角色 UID 不可变更。");
        await Task.Run(()=>store.Save(copy,false));
        guard();
        _file=copy;
        await RenderAsync();
    }

    private bool Confirm(string message) => MessageBox.Show(Window.GetWindow(this),message,"游戏档案",
        MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes;

    private static string ReadJson(string path)
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if (file.Length is 0 or > 33554432) throw new InvalidDataException("请选择非空且不超过 32 MB 的 JSON 文件。");
        using var reader=new StreamReader(file,new UTF8Encoding(false,true));
        return reader.ReadToEnd();
    }

    private string? OpenJson()
    {
        var picker=new OpenFileDialog { Filter="JSON 文件|*.json",CheckFileExists=true };
        return picker.ShowDialog(Window.GetWindow(this))==true?picker.FileName:null;
    }
    private string? ChooseUid(string[] ids, string typed)
    {
        if (ids.Length==0)
        {
            if (!IsUid(typed)) throw new InvalidDataException("文件没有 UID。请在角色栏填写 UID 后重新导入。");
            return typed;
        }
        if(ids.Length==1) return ids[0];
        var choices=new ComboBox { ItemsSource=ids, SelectedItem=typed, Width=170 };
        var ok=new Button { Content="导入所选 UID", IsDefault=true, Padding=new Thickness(10,4,10,4) };
        var dialog=new Window { Title="文件包含多个 UID",Owner=Window.GetWindow(this),ShowInTaskbar=false,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,SizeToContent=SizeToContent.WidthAndHeight,
            ResizeMode=ResizeMode.NoResize, Content=new StackPanel{Margin=new Thickness(20),Children={Line(choices,ok)}} };
        ok.Click+=(_,_)=>{if(choices.SelectedIndex>=0)dialog.DialogResult=true;};
        return dialog.ShowDialog()==true ? (string)choices.SelectedItem : null;
    }
    private async Task ImportAsync()
    {
        var (store,guard)=Context();
        if (OpenJson() is not string path) return;
        string json=await Task.Run(()=>ReadJson(path));
        var ids=await Task.Run(()=>ListUids(json));
        guard();
        var typed=_roles.Text.Trim();
        if(ChooseUid(ids,typed) is not string uid) return;
        var (file,result,inventory)=await Task.Run(()=>
        {
            var prior=store.Load(uid);
            var parsed=Import(json,uid,prior.Data);
            bool hasMaterials=parsed.Format=="GOOD" && JsonDocumentHasMaterials(json);
            return (prior,parsed,hasMaterials);
        });
        guard();
        string warning=ids.Length==0?"文件没有 UID，请确认归属。\n":
            typed!="" && typed!=uid?$"文件 UID 与当前输入的 {typed} 不同，将切换到独立档案 {uid}。\n":"";
        if(inventory && result.Data.Good["materials"] is System.Text.Json.Nodes.JsonObject items)
        {
            var preview=items.Take(3).Select(kv=>GameArchiveEngine.Name(kv.Key)+" × "+kv.Value);
            warning+=items.Count==0?"文件包含空材料表，确认后当前库存将为空。\n":$"材料 {items.Count:N0} 种   {string.Join("、",preview)}\n";
        }
        string details=result.Format=="GOOD"?"只替换文件中提供的栏目，空栏目会清空对应数据。":"按记录 ID 合并，保留已有历史。";
        string change=inventory&&_published==uid?"\n当前背包来源的库存也会更新。":"";
        if (!Confirm($"{warning}会话   {Session.User}\n角色   {uid}\n{result.Format}   {result.Added:N0} 条，重复 {result.Duplicates:N0} 条\n{details}{change}\n\n确认导入？")) return;
        file.Data=result.Data;
        file.Imported=DateTime.UtcNow;
        await Task.Run(()=>store.Save(file,inventory));
        guard();
        _sections.SelectedValue=result.Format=="GOOD"?(inventory?"materials":new[]{"characters","weapons","artifacts","collections","quests","challenges","todos"}
            .FirstOrDefault(x=>file.Data.Good.ContainsKey(x)||file.Data.Extras.ContainsKey(x))??"materials"):"wishes";
        await ReloadAsync(uid);
    }
    private static bool JsonDocumentHasMaterials(string json)
    {
        using var doc=JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("materials",out _);
    }
    private async Task ChangeSourceAsync(bool enable)
    {
        var (store,guard)=Context();
        string uid=enable?RequireRole():"";
        if(uid==_published) return;
        if(!Confirm($"将 {Session.User} 的背包来源改为 {(enable?"游戏档案 "+uid:"BGI 扫描")}？\n有该会话读取权限的客户端将同步看到所选库存和历史。"))return;
        string expected=_published;
        string current=_file.Data.Uid;
        await Task.Run(()=>store.Publish(uid,expected));
        guard();
        await ReloadAsync(current);
    }
    private async Task DeleteAsync()
    {
        string uid=RequireRole();
        if (_file.Revision=="") throw new InvalidDataException("当前角色尚未保存。");
        if(!Confirm($"永久删除 {Session.User} 的 {uid} 档案、库存历史和计划？\n如已设为背包来源，将恢复 BGI 扫描。"))return;
        var (store,guard)=Context();
        var file=_file;
        await Task.Run(()=>store.Delete(file));
        guard();
        await ReloadAsync("");
    }

    private sealed record PlanFile(int Version,string Uid,Goal[] Goals);

    private async Task ImportPlanAsync()
    {
        string uid=RequireRole();
        var (_,guard)=Context();
        if(OpenJson() is not string path) return;
        var plan=await Task.Run(()=>
        {
            var data=JsonSerializer.Deserialize<PlanFile>(ReadJson(path),new JsonSerializerOptions{AllowDuplicateProperties=false});
            if(data is not { Version:1,Goals.Length:<=2048 } || uid!=data.Uid ||
                data.Goals.Any(x=>x==null || string.IsNullOrWhiteSpace(x.Key) || x.Key.Length>128 ||
                    x.Key.Any(char.IsControl) || x.Target<=0) || data.Goals.Select(x=>x.Key).Distinct().Count()!=data.Goals.Length)
                throw new InvalidDataException("计划 UID、版本或材料目标无效。");
            Plan(new Archive(),data.Goals);
            return data;
        });
        guard();
        if(!Confirm($"用文件中的 {plan.Goals.Length} 项材料目标替换 {Session.User} · {uid} 的计划？"))return;
        _sections.SelectedValue="plan";
        await SaveAsync(file=>file.Goals=plan.Goals.ToList());
    }

    private async Task ExportAsync(string format)
    {
        string uid=RequireRole();
        var (_,guard)=Context();
        var file=_file;
        string text=await Task.Run(()=>format switch
        {
            "计划"=>JsonSerializer.Serialize(new PlanFile(1,uid,file.Goals.ToArray())),
            "UIGF"=>ExportUigf(file.Data),
            _=>ExportGood(file.Data)
        });
        guard();
        var picker=new SaveFileDialog { Title="导出文件包含角色 UID，请妥善保管", Filter="JSON 文件|*.json",
            FileName=$"{format}-{uid}.json",OverwritePrompt=true,AddExtension=true };
        if(picker.ShowDialog(Window.GetWindow(this))!=true)return;
        string path=picker.FileName;
        if(!string.Equals(Path.GetExtension(path),".json",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择 JSON 文件。");
        await Task.Run(()=>
        {
            guard();
            string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                using(var stream=new FileStream(temp, FileMode.CreateNew,FileAccess.Write,FileShare.None))
                using(var writer=new StreamWriter(stream,new UTF8Encoding(false))) writer.Write(text);
                guard();
                File.Move(temp,path,true);
            }
            finally { if(File.Exists(temp)) File.Delete(temp); }
        });
        guard();
        _status.Text="已导出 "+format+"。文件含 UID，请妥善保管。";
    }
}
