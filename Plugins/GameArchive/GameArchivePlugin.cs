using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Services;

namespace SoulLink.Plugins.GameArchive;

public sealed class GameArchivePlugin : IDesktopSidebarModule, IDesktopDataSource, IDesktopModuleUpdateGuard
{
    public string Id => "game-archive";
    private readonly object _gate = new();
    private bool _enabled, _suspended;
    private int _leases;

    public void Start() { lock (_gate) _enabled = true; }
    public Task StopAsync()
    {
        lock (_gate) _enabled = false;
        return Task.CompletedTask;
    }

    public bool TrySuspendForUpdate()
    {
        lock (_gate)
        {
            if (!_enabled || _leases > 0) return false;
            return _suspended = true;
        }
    }

    public void ResumeAfterFailedUpdate() { lock (_gate) _suspended = false; }

    internal IDisposable Lease()
    {
        lock (_gate)
        {
            if (!_enabled || _suspended) throw new OperationCanceledException();
            ++_leases;
            return new Lifetime(this);
        }
    }

    private sealed class Lifetime(GameArchivePlugin module) : IDisposable
    {
        public void Dispose() { lock(module._gate) --module._leases; }
    }

    internal static Owner Resolve(string id)
    {
        var profile = ModuleMessaging.ProfileKey;
        var account = AccountScope.Accounts().SingleOrDefault(a => a.Id == id);
        if (account == null || string.IsNullOrWhiteSpace(account.UserName) || string.IsNullOrWhiteSpace(id))
            throw new UnauthorizedAccessException("会话不可用。");
        return new(profile,id,account.UserName);
    }

    internal void Check(Owner owner, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
            if (!_enabled || _suspended) throw new OperationCanceledException();
        if (owner != Resolve(owner.Id)) throw new OperationCanceledException();
    }

    public FrameworkElement CreateLobbyView() => new ArchiveView(this);
    public void SetLobbyViewActive(FrameworkElement view, bool active)
    {
        if (view is ArchiveView page) page.SetActive(active);
    }

    public byte[] Snapshot(string operation, string accountId)
    {
        if (operation!="inventory-v1") throw new NotSupportedException();
        using var lease = Lease();
        var token = ModuleMessaging.AccountLifetime;
        var owner = Resolve(accountId);
        return new ArchiveStore(AppIdentity.DataDir,owner,()=>Check(owner,token)).Snapshot();
    }
}
