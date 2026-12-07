using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Plugins.FreeRdp;

public sealed class FreeRdpPlugin : ISoulLinkDesktopPlugin, IExperimentalRdpRender
{
    private readonly HashSet<RdpRenderClient> _clients = new();
    private RdpHardwareAdapterProbe? _adapterProbe;

    bool IExperimentalRdpRender.HasRenderClient => RdpRenderClient.IsPackaged;
    bool IExperimentalRdpRender.HasHardwareDecodeClient => RdpRenderClient.IsHardwarePackaged;
    bool IExperimentalRdpRender.HasNativePresenter => RdpRenderClient.IsPackaged;
    bool IExperimentalRdpRender.HasHardwareAdapterPreferences => RdpRenderClient.IsHardwarePackaged;
    bool IExperimentalRdpRender.HasCodecPreferences => RdpRenderClient.IsPackaged && RdpRenderClient.IsHardwarePackaged;
    bool IExperimentalRdpRender.HasPauseMaskSettings => RdpRenderClient.IsPackaged;
    Task<RdpHardwareDecodeAdapters> IExperimentalRdpRender.GetHardwareDecodeAdaptersAsync(CancellationToken cancellationToken)
        => _adapterProbe?.GetAsync(cancellationToken) ?? Task.FromResult(RdpHardwareDecodeAdapters.None);

    IExperimentalRdpRenderClient IExperimentalRdpRender.CreateRenderClient()
    {
        if (_suspended) throw new System.InvalidOperationException("FreeRDP 模块正在切换版本。");
        var client = new RdpRenderClient();
        _clients.Add(client);
        client.Closed += () => _clients.Remove(client);
        return client;
    }

    private bool _suspended;
    public string Id => ExperimentalModule.FreeRdpId;
    public void Start()
    {
        _suspended = false;
        _adapterProbe ??= new RdpHardwareAdapterProbe();
    }
    public bool TrySuspendForUpdate() => _suspended = _clients.Count == 0;
    public void ResumeAfterFailedUpdate() => _suspended = false;
    public System.Windows.FrameworkElement CreateLobbyView()
    {
        var text = new System.Windows.Controls.TextBlock
        {
            Text = "启用 Experimental 后，在「远程控制 → 用户配置」选择 FreeRDP，再从画面顶栏选择输出模式。"
                + "远端遮罩适用于已授权远控并投送代理的同机 RDP 会话。切换到正常渲染可撤下遮罩。",
            TextWrapping = System.Windows.TextWrapping.Wrap,
            Margin = new System.Windows.Thickness(12)
        };
        text.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextPrimary");
        return text;
    }
    public void SetLobbyViewActive(System.Windows.FrameworkElement view, bool active) { }
    public Task StopAsync()
    {
        var probe = Interlocked.Exchange(ref _adapterProbe, null);
        return Task.WhenAll(_clients.ToArray().Select(client => client.CloseAsync())
            .Append(probe?.StopAsync() ?? Task.CompletedTask));
    }
}
