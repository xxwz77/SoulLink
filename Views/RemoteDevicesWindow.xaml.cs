using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class RemoteDevicesWindow : Window
{
    public sealed record SessionRow(string Label, string State, string Details);
    private CancellationTokenSource? _request;
    private bool _closed;
    private bool _updatingDevices;

    public RemoteDevicesWindow() => InitializeComponent();

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        RemoteTrustEntries.SetActive(true);
        await ReloadAsync();
    }

    private async void Reload_Click(object sender, RoutedEventArgs e)
    {
        RemoteTrustEntries.Refresh();
        await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        string? prior = (DeviceList.SelectedItem as RemoteLink.Device)?.Id;
        var lifetime = BeginRequest();
        DeleteDeviceButton.Visibility = Visibility.Collapsed;
        DeviceStatus.Text = "正在读取设备…";
        try
        {
            await RemoteLink.RefreshAccountAsync(lifetime.Token);
            var devices = (await RemoteLink.DevicesAsync(lifetime.Token))
                .OrderByDescending(device => device.Online).ThenBy(device => device.Name, StringComparer.CurrentCulture).ToArray();
            if (!Current(lifetime)) return;
            var selected = devices.FirstOrDefault(device => device.Id == prior) ?? devices.FirstOrDefault();
            _updatingDevices = true;
            try
            {
                DeviceList.ItemsSource = devices;
                DeviceList.SelectedItem = selected;
            }
            finally { _updatingDevices = false; }
            if (selected != null) await LoadOverviewAsync(selected);
            else
            {
                SessionList.ItemsSource = null;
                DeviceStatus.Text = "当前账号没有远程设备。";
            }
        }
        catch (OperationCanceledException) when (!Current(lifetime)) { }
        catch (Exception error) { if (Current(lifetime)) DeviceStatus.Text = error.Message; }
        finally { EndRequest(lifetime); }
    }

    private async void DeviceSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingDevices && DeviceList.SelectedItem is RemoteLink.Device device) await LoadOverviewAsync(device);
    }

    private async Task LoadOverviewAsync(RemoteLink.Device device)
    {
        var lifetime = BeginRequest();
        SessionList.ItemsSource = null;
        DeleteDeviceButton.Visibility = !device.Online && device.CanDelete ? Visibility.Visible : Visibility.Collapsed;
        if (!device.Online)
        {
            DeviceStatus.Text = device.Name + " · 离线";
            EndRequest(lifetime);
            return;
        }
        DeviceStatus.Text = $"正在读取「{device.Name}」概览…";
        try
        {
            var sessions = await RemoteLink.OverviewAsync(device, lifetime.Token);
            if (!Current(lifetime)) return;
            SessionList.ItemsSource = sessions.Select(session => new SessionRow(
                string.IsNullOrWhiteSpace(session.Label) ? session.User : session.Label,
                (session.Online ? "在线" : "离线") + (session.BgiRunning ? " · BGI 运行中" : ""),
                string.Join(" · ", new[] { session.TaskName, session.ConfigGroup, session.Screen }
                    .Where(value => !string.IsNullOrWhiteSpace(value))))).ToArray();
            DeviceStatus.Text = sessions.Count == 0 ? "当前设备没有可用概览。" : device.Name + " · 只读概览";
        }
        catch (OperationCanceledException) when (!Current(lifetime)) { }
        catch (Exception error) { if (Current(lifetime)) DeviceStatus.Text = error.Message; }
        finally { EndRequest(lifetime); }
    }

    private async void DeleteDevice_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is not RemoteLink.Device { Online: false, CanDelete: true } device ||
            MessageBox.Show(this, $"从当前账号删除「{device.Name}」？手机端也会移除这台设备。",
                "删除设备", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        var request = BeginRequest();
        DeleteDeviceButton.Visibility = Visibility.Collapsed;
        try
        {
            await RemoteLink.DeleteDeviceAsync(device, request.Token);
            if (Current(request)) await ReloadAsync();
        }
        catch (OperationCanceledException) when (!Current(request)) { }
        catch (Exception error) { if (Current(request)) DeviceStatus.Text = error.Message; }
        finally { EndRequest(request); }
    }

    private CancellationTokenSource BeginRequest()
    {
        _request?.Cancel();
        _request = new CancellationTokenSource();
        return _request;
    }

    private bool Current(CancellationTokenSource lifetime) => !_closed && _request == lifetime;

    private void EndRequest(CancellationTokenSource lifetime)
    {
        if (_request == lifetime) _request = null;
        lifetime.Dispose();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _closed = true;
        _request?.Cancel();
        RemoteTrustEntries.SetActive(false);
    }
}
