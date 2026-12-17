using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using SoulLink.Models;

namespace SoulLink.Services;

internal enum DeliveryChannelState { Online, Waiting, Disconnected }

internal readonly record struct DeliveryChannelSummary(int Online, int Waiting, int Disconnected)
{
    internal int Total => Online + Waiting + Disconnected;

    internal static DeliveryChannelSummary From(IEnumerable<DeliveryChannelState> channels)
    {
        int online = 0, waiting = 0, disconnected = 0;
        foreach (var channel in channels)
        {
            switch (channel)
            {
                case DeliveryChannelState.Online: online++; break;
                case DeliveryChannelState.Waiting: waiting++; break;
                case DeliveryChannelState.Disconnected: disconnected++; break;
            }
        }
        return new(online, waiting, disconnected);
    }
}

internal static class AgentDeliveryChannels
{
    private readonly record struct Binding(int SessionId, string OwnerSid, long LogonTime, long Generation)
    {
        internal bool Matches(RdpSessionOperation.Session login) => SessionId == login.Id
            && OwnerSid == login.OwnerSid && LogonTime == login.LogonTime;
    }

    private static readonly ConcurrentDictionary<RelayClient, AgentDeliveryMode> Pending = new();
    private static readonly ConcurrentDictionary<(AgentDeliveryMode Mode, string Account), Binding> ConnectedHistory = new();

    // An existing command channel can require repair even when the user never requested
    // automatic RDP login. Never open a desktop or follow history into a different login.
    internal static int RepairSession(Account account, AgentDeliveryMode mode)
    {
        if (mode == AgentDeliveryMode.Manual ||
            !ConnectedHistory.TryGetValue((mode, account.Id), out var previous) ||
            (account.SessionId > 0 && previous.SessionId != account.SessionId) ||
            Pending.Keys.Any(relay => relay.AccountId == account.Id) ||
            RdpSessionOperation.Inspect(previous.SessionId, requireActualDisconnectedState: true) is not { State: "Active" } login ||
            !previous.Matches(login) || login.OwnerSid != RdpSessionOperation.ResolveOwner(account.UserName))
            return 0;
        return previous.SessionId;
    }

    internal static IDisposable StartWaiting(RelayClient relay, AgentDeliveryMode mode)
    {
        Pending[relay] = mode;
        AgentSync.RequestRecheck("代理通道开始等待");
        return new WaitingLease(relay);
    }

    internal static void Registered(RelayClient relay)
    {
        if (relay.DeliveryMode is { } mode && relay.AccountId is { Length: > 0 } account &&
            relay.DeliveryOwnerSid is { } owner && relay.DeliverySessionLogon > 0)
        {
            var binding = new Binding(relay.SessionId, owner, relay.DeliverySessionLogon, relay.RegistrationGeneration);
            ConnectedHistory.AddOrUpdate((mode, account), binding, (_, previous) =>
                previous.Generation > binding.Generation ? previous : binding);
        }
        AgentSync.RequestRecheck("代理命令通道已连接");
    }

    internal static DeliveryChannelSummary? Inspect(AgentDeliveryMode mode, AppConfig config)
    {
        var live = RelayClient.ReadRegistered().Where(relay => relay.DeliveryMode == mode).ToArray();
        var waiting = Pending.Where(entry => entry.Value == mode).Select(entry => entry.Key).ToArray();
        var auto = (mode == AgentDeliveryMode.Manual ? Array.Empty<string>() :
            config.Settings.AutoConnectAccountIds?.ToArray() ?? Array.Empty<string>()).ToHashSet(StringComparer.Ordinal);
        var channels = new List<DeliveryChannelState>();
        foreach (var account in AccountScope.Accounts(config))
        {
            if (!AccountScope.UsesLocalDelivery(account) || AccountScope.IsPrimaryUser(account, config))
                continue;
            var assigned = live.Where(relay => relay.AccountId == account.Id).ToArray();
            var starting = waiting.Where(relay => relay.AccountId == account.Id).ToArray();
            bool configured = auto.Contains(account.Id);
            bool previouslyConnected = ConnectedHistory.TryGetValue((mode, account.Id), out var previous);
            if (!configured && !previouslyConnected && assigned.Length == 0 && starting.Length == 0)
                continue;

            var available = assigned.Where(relay => relay.IsDeliveryCommandAvailable()).ToArray();
            if (available.Length > 0 && available.All(relay => relay.DeliveryOwnerSid == null || relay.DeliverySessionLogon <= 0))
                return null;

            var sessionIds = assigned.Concat(starting).Select(relay => relay.SessionId)
                .Append(previous.SessionId).Append(account.SessionId)
                .Append(AccountStateCenter.Get(account.Id)?.SessionId ?? 0)
                .Where(id => id > 0 && (account.SessionId <= 0 || account.SessionId == id)).Distinct();
            string? owner = RdpSessionOperation.ResolveOwner(account.UserName);
            if (owner == null)
            {
                if (available.Length > 0) return null;
                continue;
            }
            var inspected = sessionIds.ToDictionary(id => id, RdpSessionOperation.Inspect);
            var logins = inspected.Values.OfType<RdpSessionOperation.Session>()
                .Where(login => login.OwnerSid == owner).ToArray();
            bool online = available.Any(relay => relay.DeliveryOwnerSid == owner &&
                logins.Any(login => login.Id == relay.SessionId && login.LogonTime == relay.DeliverySessionLogon));
            if (!online && available.Any(relay => relay.DeliveryOwnerSid == null ||
                (relay.DeliveryOwnerSid == owner && inspected.TryGetValue(relay.SessionId, out var login) && login == null)))
                return null;
            if (logins.Length == 0) continue;

            bool pending = starting.Any(relay => logins.Any(login => login.Id == relay.SessionId));
            bool disconnected = previouslyConnected && logins.Any(previous.Matches);
            if (online || pending || disconnected || configured)
                channels.Add(Resolve(online, pending, disconnected));
        }
        return DeliveryChannelSummary.From(channels);
    }

    internal static DeliveryChannelSummary InspectPairedLan(AppConfig config)
        => DeliveryChannelSummary.From(AccountScope.Accounts(config)
            .Where(account => account.LanAgentBinding is { Length: 64 })
            .Select(account => LanAgentHost.Online(account.Id) ? DeliveryChannelState.Online : DeliveryChannelState.Waiting));

    internal static DeliveryChannelState Resolve(bool online, bool pending, bool disconnected)
        => online ? DeliveryChannelState.Online : pending || !disconnected
            ? DeliveryChannelState.Waiting : DeliveryChannelState.Disconnected;

    private sealed class WaitingLease(RelayClient relay) : IDisposable
    {
        public void Dispose()
        {
            if (Pending.TryRemove(relay, out _)) AgentSync.RequestRecheck("代理通道等待结束");
        }
    }
}
