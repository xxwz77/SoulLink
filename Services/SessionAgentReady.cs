#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

public static partial class ModuleMessaging
{
    internal static Func<Account, int, Func<bool>, Task<bool>>? RestoreSessionAgent;

    // Only prepare the command channel. This never launches or replays a module job.
    public static async Task<bool> EnsureSessionAgentAsync(string accountId, int expectedSession,
        Func<bool> authorized, CancellationToken ct)
    {
        var config = App.Config;
        var account = config.Accounts.SingleOrDefault(a => a.Id == accountId);
        if (account == null || !AccountScope.IsAllowed(account, config) || !AccountScope.UsesLocalDelivery(account)
            || !authorized()) return false;
        ct.ThrowIfCancellationRequested();
        if (App.IsCoopClient || AccountScope.IsPrimaryUser(account, config))
            return expectedSession == 0 || expectedSession == SessionService.CurrentSessionId;

        var target = RdpTarget.From(account);
        var mode = config.Settings.DeliveryMode;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        try
        {
            int id = expectedSession;
            if (id == 0)
                id = SessionService.Find(await SessionService.QueryAsync().WaitAsync(token).ConfigureAwait(false), target.User)?.Id ?? 0;
            if (id <= 0 || target.SessionId > 0 && target.SessionId != id ||
                RdpSessionOperation.Inspect(id, requireActualDisconnectedState: true) is not { } login ||
                login.OwnerSid != RdpSessionOperation.ResolveOwner(target.User)) return false;

            bool Current() => !token.IsCancellationRequested && !RdpSessionOperation.IsDesktopExiting &&
                authorized() && ReferenceEquals(config, App.Config) && config.Settings.DeliveryMode == mode &&
                config.Accounts.Contains(account) && AccountScope.IsAllowed(account, config) && RdpTarget.From(account) == target &&
                RdpSessionOperation.Inspect(id, requireActualDisconnectedState: true) is { } now &&
                login.OwnerSid == now.OwnerSid && login.LogonTime == now.LogonTime;
            async Task<bool> Probe()
            {
                if (RelayClient.ReadyFor(account, id) is not { } relay) return false;
                bool Bound() => Current() && ReferenceEquals(relay, RelayClient.FindLiveBySession(id));
                var pong = await relay.SendAsync(new { Cmd = "ping" }, 1800, token, Bound).ConfigureAwait(false);
                return pong is { Ok: true } && pong.SessionId == id && (mode == AgentDeliveryMode.Manual ||
                    pong.Nonce == relay.DeploymentNonce && (!relay.BrokerBacked || pong.DesktopOk && pong.Elevated))
                    && Bound() && ReferenceEquals(relay, RelayClient.ReadyFor(account, id));
            }
            async Task Restore()
            {
                if (mode == AgentDeliveryMode.Manual || RestoreSessionAgent is not { } restore) return;
                await restore(account, id, Current).WaitAsync(token).ConfigureAwait(false);
            }

            return await AgentReadiness.WaitAsync(Current, Probe, Restore, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        finally { timeout.Cancel(); }
    }
}
