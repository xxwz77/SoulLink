using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services
{
    public enum ConnState
    {
        Unknown,
        Connecting,
        Connected,
        Disconnected
    }

    /// <summary>大厅列表用于检查连接，只有房间内已上线的设备需要心跳。</summary>
    public sealed class LobbyConnection
    {
        public static LobbyConnection Instance { get; } = new LobbyConnection();

        public event Action<ConnState, string>? StateChanged;
        public ConnState State { get; private set; } = ConnState.Unknown;
        public string LastError { get; private set; } = "";

        private const int HeartbeatIntervalSeconds = 10;
        private static readonly TimeSpan MembershipCheckInterval = TimeSpan.FromSeconds(30);
        private readonly Lock _gate = new();
        private IDisposable? _heartbeatSub;
        private CancellationTokenSource? _roomCancellation;
        private volatile string _roomServer = "";
        private DateTime _lastMembershipCheck;
        private CancellationTokenSource? _inFlight;

        private LobbyConnection() { }

        internal void BeginConnectionCheck()
        {
            if (_roomServer != LobbyApi.BaseUrl) StopRoomHeartbeat();
            SetState(LobbyApi.HasServer ? ConnState.Connecting : ConnState.Disconnected,
                LobbyApi.HasServer ? "" : "未配置服务器地址");
        }

        internal void ReportRoomList(bool ok, IReadOnlyList<LobbyApi.RoomDto> rooms)
        {
            if (ok)
            {
                bool inRoom = HasOnlineSeat(rooms);
                UpdateRoomHeartbeat(inRoom);
                SetState(ConnState.Connected, "");
            }
            else
            {
                if (_roomServer != LobbyApi.BaseUrl || !LobbyApi.HasServer) StopRoomHeartbeat();
                SetState(ConnState.Disconnected, LobbyApi.HasServer ? "无法读取房间列表" : "未配置服务器地址");
            }
        }

        private static bool HasOnlineSeat(IReadOnlyList<LobbyApi.RoomDto> rooms)
        {
            string device = DeviceIdentity.Code;
            return rooms.Any(room => room.Seats.Any(seat =>
                seat.Online && string.Equals(seat.DeviceCode, device, StringComparison.OrdinalIgnoreCase)));
        }

        private void UpdateRoomHeartbeat(bool inRoom)
        {
            lock (_gate) UpdateRoomHeartbeatLocked(inRoom);
        }

        private void UpdateRoomHeartbeatLocked(bool inRoom)
        {
            if (!inRoom)
            {
                StopRoomHeartbeat();
                return;
            }

            _lastMembershipCheck = DateTime.UtcNow;
            if (_heartbeatSub != null && _roomServer == LobbyApi.BaseUrl) return;

            StopRoomHeartbeat();
            _roomServer = LobbyApi.BaseUrl;
            _roomCancellation = new CancellationTokenSource();
            var room = _roomCancellation;
            _heartbeatSub = TickHub.RegisterBackground("LobbyHeartbeat", HeartbeatIntervalSeconds,
                () => _ = TickAsync(room));
        }

        internal void StopRoomHeartbeat()
        {
            lock (_gate) StopRoomHeartbeatLocked();
        }

        private void StopRoomHeartbeatLocked()
        {
            _heartbeatSub?.Dispose();
            _heartbeatSub = null;
            _roomCancellation?.Cancel();
            _roomCancellation?.Dispose();
            _roomCancellation = null;
            _roomServer = "";
        }

        private async Task TickAsync(CancellationTokenSource room)
        {
            CancellationToken ct;
            DateTime? check = null;
            lock (_gate)
            {
                if (_roomCancellation != room || _inFlight == room) return;
                if (_roomServer != LobbyApi.BaseUrl)
                {
                    StopRoomHeartbeatLocked();
                    return;
                }
                ct = room.Token;
                _inFlight = room;
                var now = DateTime.UtcNow;
                if (now - _lastMembershipCheck >= MembershipCheckInterval)
                    check = _lastMembershipCheck = now;
            }

            bool Current() => _roomCancellation == room && _roomServer == LobbyApi.BaseUrl;
            try
            {
                if (check.HasValue)
                {
                    var (ok, _, rooms) = await LobbyApi.ListRoomsAsync(ct).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (!Current()) return;
                        if (ok && check == _lastMembershipCheck && !HasOnlineSeat(rooms))
                        {
                            StopRoomHeartbeatLocked();
                            return;
                        }
                    }
                }

                bool connected = await LobbyApi.HeartbeatAsync(ct).ConfigureAwait(false);
                lock (_gate)
                    if (Current()) SetState(connected ? ConnState.Connected : ConnState.Disconnected, connected ? "" : "心跳失败");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                App.AppendErrorLog("LobbyHeartbeat", ex);
                lock (_gate) if (Current()) SetState(ConnState.Disconnected, "心跳失败");
            }
            finally
            {
                lock (_gate) if (_inFlight == room) _inFlight = null;
            }
        }

        private void SetState(ConnState state, string error)
        {
            lock (_gate)
            {
                if (State == state && LastError == error) return;
                State = state;
                LastError = error;
                StateChanged?.Invoke(state, error);
            }
        }
    }
}
