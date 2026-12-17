using Mistletoe.Shared;
using SoulLink.Services;

namespace MultiplayerHoeingAssistant.Services;

// Supply the receiver's logging hooks locally. The desktop archive is shared
// with other modules and must never be enumerated or uploaded by a room.
internal sealed partial class HostLaunchAgent
{
    private readonly Dictionary<string, string> _networkStatus = new();

    private static void Record(LocalHostPair pair, string message) =>
        ApplicationLog.Write("nexus-bgi-holder", message);

    private void Network(LocalHostPair pair, string message)
    {
        lock (_gate)
        {
            if (Current(pair) == null || _networkStatus.GetValueOrDefault(pair.DeviceId) == message) return;
            _networkStatus[pair.DeviceId] = message;
        }
        Record(pair, message);
        StatusChanged?.Invoke(pair.DeviceId, message);
    }

    // RemoveAction also deletes the replay barrier. Never clear a reservation
    // from under a pending connection, even after a confirmation dialog.
    internal void RemoveIdleAction(string id)
    {
        lock (_gate)
        {
            if (_settings.Runs.ContainsKey(id))
                throw new InvalidOperationException("请先核实退出并清除启动记录。");
            RemoveAction(id);
        }
    }

    internal void ConfirmIdleExit(string id, LocalHostRun expected)
    {
        lock (_gate)
        {
            if (_hostedInFlight != 0) throw new InvalidOperationException("仍在连接，请稍后再核实。");
            ConfirmExited(id, expected);
        }
    }

    // ApplicationLog owns retention. This module never enables log sharing.
    private static void PruneLogs() { }
    private static HostLogFile[] ListLogs(LocalHostPair pair) => [];
    private static void SendLog(LocalHostPair pair, HostLogRequest request) { }
    private void SetLogSharing(string id, bool enabled)
    {
        if (enabled) throw new NotSupportedException();
        lock (_gate)
        {
            var pair = _settings.Pairings.Single(p => p.DeviceId == id);
            Save(WithPair(_settings, pair with { ShareLogs = false }));
        }
    }
}
