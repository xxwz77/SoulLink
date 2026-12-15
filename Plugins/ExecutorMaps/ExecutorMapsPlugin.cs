using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using SoulLink.CoopSeat;
using SoulLink.Services;

namespace SoulLink.Plugins.ExecutorMaps;

public sealed class ExecutorMapsPlugin : IDesktopSidebarModule, IDesktopDataSource, IDesktopModuleUpdateGuard
{
    public string Id => "executor-maps";
    private readonly object gate = new();
    private bool paused = true;
    private int busy;
    private Task? import;
    private CancellationTokenSource life = new();
    private sealed record Settings(string BgiDirectory = "", string Version = "");
    public void Start() { lock (gate) { if (life.IsCancellationRequested) life = new(); paused = false; } }
    public bool TrySuspendForUpdate()
    {
        lock (gate)
        {
            if (busy != 0 || import is { IsCompleted: false }) return false;
            return paused = true;
        }
    }
    public void ResumeAfterFailedUpdate() => Start();
    public async Task StopAsync()
    {
        lock (gate) paused = true;
        life.Cancel();
        if (import != null) await import;
    }

    private MapLibrary.Copy Open(string accountId, bool refresh)
    {
        lock (gate)
        {
            if (paused) throw new OperationCanceledException();
            busy++;
        }
        try
        {
            var profile = ModuleMessaging.ProfileKey;
            var account = AccountScope.Accounts().Single(a => a.Id == accountId);
            var root = AppIdentity.DataDir;
            var folder = ExecutorFiles.Folder(root, "地图资源", "配置文件");
            var config = Path.Combine(folder, ExecutorFiles.Session(profile,accountId,account.UserName) + ".json");
            var settings = File.Exists(config) ? ExecutorFiles.Load<Settings>(config) : new Settings();
            var maps = ExecutorFiles.Folder(root, "地图资源", "地图文件");
            if (!refresh && settings.Version is { Length: 64 } version && version.All(char.IsAsciiHexDigit))
            {
                var path = Path.Combine(maps, version);
                ExecutorFiles.Local(path);
                var copy = new MapLibrary.Copy(path, ExecutorFiles.Load<Dictionary<string,string>>(Path.Combine(path,"index.json")));
                if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(copy.Files))) != version)
                    throw new InvalidDataException("地图索引已变化。");
                MapLibrary.Check(copy);
                return copy;
            }
            var source = settings.BgiDirectory;
            if (string.IsNullOrWhiteSpace(source)) source = Path.GetDirectoryName(BgiPathResolver.GetBoundPath(account.UserName));
            if (string.IsNullOrWhiteSpace(source) || !Path.IsPathFullyQualified(source) || source.StartsWith(@"\\"))
                throw new InvalidDataException("请绑定此会话的本机 BetterGI 后导入地图。");
            var imported = MapLibrary.Import(root, source, life.Token);
            ExecutorFiles.Write(Path.Combine(imported.Directory, "index.json"), JsonSerializer.SerializeToUtf8Bytes(imported.Files), true);
            if (ModuleMessaging.ProfileKey != profile) throw new OperationCanceledException();
            ExecutorFiles.Write(config, JsonSerializer.SerializeToUtf8Bytes(settings with
            {
                Version = Path.GetFileName(imported.Directory)
            }, ExecutorFiles.Json), true);
            return imported;
        }
        finally { lock (gate) busy--; }
    }

    public byte[] Snapshot(string operation, string accountId) => operation == "maps-v1"
        ? JsonSerializer.SerializeToUtf8Bytes(Open(accountId, false)) : throw new NotSupportedException();

    public FrameworkElement CreateLobbyView()
    {
        var panel = new StackPanel { Margin = new Thickness(24), MaxWidth = 650, HorizontalAlignment = HorizontalAlignment.Left };
        var target = new ComboBox { ItemsSource = AccountScope.Accounts(), DisplayMemberPath = "UserName",
            SelectedValuePath = "Id", SelectedIndex = 0, MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Left };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var button = new Button { Content = "从本地 BGI 导入或更新", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0,14,0,14) };
        async Task ImportAsync(string id)
        {
            button.IsEnabled = false;
            status.Text = "正在校验地图和传送点…";
            try
            {
                var copy = await Task.Run(() => Open(id, true), life.Token);
                status.Text = "已导入，下一次执行生效。\n" + copy.Directory;
            }
            catch (OperationCanceledException) { status.Text = "已取消导入。"; }
            catch (Exception e) { status.Text = "未切换地图。 " + e.Message; }
            finally { button.IsEnabled = true; }
        }
        button.Click += async (_,_) =>
        {
            if (target.SelectedValue is not string id || paused || import is { IsCompleted:false }) return;
            await (import = ImportAsync(id));
        };
        panel.Children.Add(new TextBlock { Text = "地图资源", FontSize = 22, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = "选择会话，从绑定的 BetterGI 导入地图特征和传送点。首次使用时会自动导入。相同版本共用一份副本。",
            Margin = new Thickness(0,8,0,20), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(target); panel.Children.Add(button); panel.Children.Add(status);
        return panel;
    }
    public void SetLobbyViewActive(FrameworkElement view, bool active) { }
}
