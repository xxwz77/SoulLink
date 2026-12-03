using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ModuleChangelogWindow : Window
{
    private readonly string _moduleId;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _showRepository;

    private ModuleChangelogWindow(string moduleId, string moduleName)
    {
        InitializeComponent();
        _moduleId = moduleId;
        var module = DesktopPlugins.Snapshot().FirstOrDefault(item => item.Id == moduleId);
        if (module?.InstalledVersion is { } installed && module.Version is { } available && installed != available)
            VersionButton.Visibility = Visibility.Visible;
        Title = Heading.Text = $"{moduleName} · 更新日志";
        Width = Math.Clamp(SystemParameters.WorkArea.Width - 32, MinWidth, Width);
        Height = Math.Clamp(SystemParameters.WorkArea.Height - 32, MinHeight, Height);
    }

    internal static void ShowFor(FrameworkElement source, string moduleId, string moduleName)
    {
        var dialog = new ModuleChangelogWindow(moduleId, moduleName) { Owner = GetWindow(source) };
        dialog.ShowDialog();
    }

    protected override async void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        var cancellation = _lifetime.Token;
        VersionText.Text = "正在读取更新日志…";
        HistoryViewer.Document = null;
        RetryButton.Visibility = Visibility.Collapsed;
        VersionButton.Content = _showRepository ? "查看已安装版本" : "查看仓库版本";
        VersionButton.IsEnabled = false;
        try
        {
            var history = await DesktopPlugins.GetChangelogAsync(_moduleId, cancellation, _showRepository);
            if (cancellation.IsCancellationRequested) return;
            VersionText.Text = history == null ? ""
                : history.IsInstalled ? $"已安装版本 {history.Version}" : $"仓库版本 {history.Version}";
            string emptyMessage = history == null ? "暂无可查的模块版本。" : "此版本未附带更新日志。";
            HistoryViewer.Document = ReleaseNotesDocument.Render(history?.Text, emptyMessage);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (cancellation.IsCancellationRequested) return;
            VersionText.Text = "";
            var message = error is InvalidDataException
                ? "模块更新日志校验失败，请重试。"
                : "暂时无法读取模块更新日志，请重试。";
            HistoryViewer.Document = ReleaseNotesDocument.Render(null, message);
            RetryButton.Visibility = Visibility.Visible;
        }
        finally
        {
            if (!cancellation.IsCancellationRequested)
                VersionButton.IsEnabled = true;
        }
    }

    private async void Version_Click(object sender, RoutedEventArgs e)
    {
        _showRepository = !_showRepository;
        await LoadAsync();
    }

    private async void Retry_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => DragMove();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        base.OnClosed(e);
    }
}
