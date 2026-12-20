using Mistletoe.Shared;
using SoulLink.Services;

namespace MultiplayerHoeingAssistant.Services;

// Supply the receiver's logging hooks locally. The desktop archive is shared
// with other modules and must never be enumerated or uploaded by a room.
internal sealed partial class HostLaunchAgent
{
    private readonly Dictionary<string, string> _networkStatus = new();

    // The external receiver also calls this hook with UID, request and room
    // details. Only fixed state transitions can be copied to the shared log.
    private static void Record(LocalHostPair pair, string message)
    {
        var state = message switch
        {
            "已配对" => "paired",
            "解除配对" => "unpaired",
            "在线" => "online",
            "暂停接令" or "暂停全部接令" => "paused",
            "恢复接令" or "恢复全部接令" => "resumed",
            "无法保存本机状态，请检查写入权限，正在重试。" => "save-failed",
            "连接中断，正在重连。" => "reconnecting",
            "未获授权，请在房间重新配对。" => "unauthorized",
            _ when message.EndsWith("房间与配对不符，已拒绝接令。", StringComparison.Ordinal) => "pair-mismatch",
            "本机已确认退出，清除启动记录" => "exit-confirmed",
            _ => null
        };
        if (state != null) ApplicationLog.Write("nexus-bgi-holder", $"operation=receiver state={state}");
    }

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
