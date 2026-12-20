using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Services;

namespace SoulLink.Plugins;

public sealed class SoulLinkRdpPlugin : ISoulLinkRdpModule, IDesktopModuleUpdateGuard, ISoulLinkRdpGraphicsPolicy, ISoulLinkRdpDevicePolicy
{
    private readonly object _gate = new();
    private readonly HashSet<Connection> _connections = [];
    private bool _accepting;

    public string Id => "soullink-rdp";
    public bool SupportsCpuGfx => true;
    public TimeSpan StartupRecoveryWindow => TimeSpan.FromSeconds(3);
    public bool SupportsConfiguredLocalGfx => true;
    public TimeSpan PollStallTimeout => TimeSpan.FromSeconds(15);
    public TimeSpan PresentationWarningDelay => TimeSpan.FromSeconds(5);
    public TimeSpan ManualInputPollTimeout => TimeSpan.FromMilliseconds(20);
    public bool SupportsInputWake => true;
    public string CpuOptionName => "CPU";
    public string CpuOptionDescription => "自动协商图形编码，解码失败时尝试兼容位图。";
    public string DefaultDevice => "auto";
    // A missing preference in an existing profile meant CPU bitmap.
    public string ResolveDevice(string? saved) => string.IsNullOrEmpty(saved) ? "cpu-gfx" : saved;

    private static string DeviceLabel(string model)
    {
        if (model.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) return "NVIDIA 独显";
        if (model.Contains("Intel", StringComparison.OrdinalIgnoreCase) &&
            (model.Contains("HD Graphics", StringComparison.OrdinalIgnoreCase) ||
             model.Contains("Iris", StringComparison.OrdinalIgnoreCase) && !model.Contains("Xe MAX", StringComparison.OrdinalIgnoreCase))) return "Intel 核显";
        return model;
    }

    public RdpGraphicsOption[] DeviceOptions(RdpGraphicsDevice[] adapters)
    {
        var options = new List<RdpGraphicsOption>
        {
            new(DefaultDevice, "自动选择（推荐）", adapters.Length == 0
                ? "当前没有可用的显卡，将自动使用 CPU。"
                : "自动选择可用显卡，图形解码失败时自动尝试 CPU。"),
            new("cpu-gfx", CpuOptionName, CpuOptionDescription)
        };
        foreach (var family in adapters.GroupBy(a => DeviceLabel(a.Model)).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var devices = family.OrderBy(a => a.Key, StringComparer.Ordinal).ToArray();
            for (int i = 0; i < devices.Length; i++)
            {
                var device = devices[i];
                string label = devices.Length == 1 ? family.Key :
                    devices.Count(other => other.Model == device.Model) > 1 ? $"{device.Model} #{i + 1}" : device.Model;
                options.Add(new(device.Key, label, $"优先使用 {device.Model}，图形解码失败时自动尝试 CPU。"));
            }
        }
        return options.ToArray();
    }

    public string DescribeGraphics(string? adapter, uint codecs)
    {
        bool cpu = adapter == null;
        string device = cpu ? "CPU" : $"GPU · {DeviceLabel(adapter!)}";
        var formats = new List<string>();
        if ((codecs & 1) != 0) formats.Add("AVC420");
        if ((codecs & 2) != 0) formats.Add("AVC444");
        if ((codecs & 4) != 0) formats.Add("AVC444v2");
        if (formats.Count > 0) formats[^1] += cpu ? " 软解" : " 硬解";
        if ((codecs & 8) != 0) formats.Add(cpu ? "RemoteFX Progressive" : "Progressive 软解合成");
        if ((codecs & 16) != 0) formats.Add("ClearCodec");
        if ((codecs & 32) != 0) formats.Add("未压缩");
        if ((codecs & 64) != 0) formats.Add("Planar");
        return $"{device} · " + (formats.Count == 0 ? "等待编码确认" : string.Join(" + ", formats));
    }

    public string? PackageDirectory { get; private set; }

    public RdpRenderer NextRenderer(RdpRenderer current, RdpRenderer tried)
    {
        // A bitmap preference can still recover on targets requiring GFX.
        var available = ~(tried | current);
        if ((available & RdpRenderer.CpuGfx) != 0) return RdpRenderer.CpuGfx;
        if ((available & RdpRenderer.Bitmap) != 0) return RdpRenderer.Bitmap;
        return RdpRenderer.None;
    }

    public bool IsGraphicsFailure(uint nativeStatus) => nativeStatus is 0x311 or 0x312 or 0x314;

    public string? DescribeFailure(uint nativeStatus) => nativeStatus switch
    {
        0x311 => "目标未提供图形通道。",
        0x312 => "已核实 Windows 会话，但未收到完整画面。",
        0x313 => "图形通道启动中断，未通过登录或协议核验。",
        0x314 => "已核实 Windows 会话，图形更新解码或提交失败。",
        0x315 => "未收到与此账号匹配的 Windows 登录通知，已停止连接。",
        _ => null
    };

    public void BindVerifiedPackage(string directory) => PackageDirectory = directory;

    public void Start()
    {
        lock (_gate) _accepting = PackageDirectory != null;
    }

    public async Task StopAsync()
    {
        Connection[] active;
        lock (_gate)
        {
            _accepting = false;
            active = [.. _connections];
        }
        try { await Task.WhenAll(Array.ConvertAll(active, connection => connection.Retire())); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            ApplicationLog.Write("RDP", $"SoulLink RDP 回收连接未完成 · 待回收 {active.Length} 个 · {error.GetType().Name}");
            throw;
        }
    }

    public IDisposable? RegisterConnection(Func<Task> retire)
    {
        lock (_gate)
        {
            if (!_accepting) return null;
            var connection = new Connection(this, retire);
            _connections.Add(connection);
            return connection;
        }
    }

    public bool TrySuspendForUpdate()
    {
        lock (_gate)
        {
            if (_connections.Count != 0) return false;
            _accepting = false;
            return true;
        }
    }

    public void ResumeAfterFailedUpdate() => Start();

    public FrameworkElement CreateLobbyView() => new System.Windows.Controls.TextBlock
    {
        Text = "远程控制 → 用户配置 → RDP 客户端 → SoulLink RDP"
    };

    public void SetLobbyViewActive(FrameworkElement view, bool active) { }

    private sealed class Connection(SoulLinkRdpPlugin module, Func<Task> retire) : IDisposable
    {
        internal Task Retire() => retire();

        public void Dispose()
        {
            lock (module._gate) module._connections.Remove(this);
        }
    }
}
