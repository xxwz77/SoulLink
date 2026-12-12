using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;

namespace SoulLink.Plugins;

public sealed class SoulLinkRdpPlugin : ISoulLinkRdpModule
{
    private readonly object _gate = new();
    private readonly HashSet<Connection> _connections = [];
    private bool _accepting;

    public string Id => "soullink-rdp";
    public bool SupportsCpuGfx => true;
    public bool SupportsConfiguredLocalGfx => true;
    public string? PackageDirectory { get; private set; }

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
        await Task.WhenAll(Array.ConvertAll(active, connection => connection.Retire()));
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
