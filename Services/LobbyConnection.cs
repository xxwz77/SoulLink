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
        private IDisposable? _heartbeatSub;
        private CancellationTokenSource? _roomCancellation;
        private string _roomServer = "";
        private DateTime _lastMembershipCheck;
        private bool _heartbeating;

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
            _heartbeatSub = TickHub.Register("LobbyHeartbeat", HeartbeatIntervalSeconds,
                () => _ = TickAsync());
        }

        internal void StopRoomHeartbeat()
        {
            _heartbeatSub?.Dispose();
            _heartbeatSub = null;
            _roomCancellation?.Cancel();
            _roomCancellation?.Dispose();
            _roomCancellation = null;
            _roomServer = "";
        }

        private async Task TickAsync()
        {
            if (_roomCancellation == null) return;
            if (_roomServer != LobbyApi.BaseUrl)
            {
                StopRoomHeartbeat();
                return;
            }
            if (_heartbeating) return;

            CancellationToken ct = _roomCancellation.Token;
            _heartbeating = true;
            try
            {
                // 页面不可见时，低频确认座位还在线，避免被发车或移出房间后继续空转。
                if (DateTime.UtcNow - _lastMembershipCheck >= MembershipCheckInterval)
                {
                    _lastMembershipCheck = DateTime.UtcNow;
                    var (ok, _, rooms) = await LobbyApi.ListRoomsAsync(ct).ConfigureAwait(true);
                    if (ct.IsCancellationRequested || _roomServer != LobbyApi.BaseUrl) return;
                    if (ok && !HasOnlineSeat(rooms))
                    {
                        StopRoomHeartbeat();
                        return;
                    }
                }

                bool connected = await LobbyApi.HeartbeatAsync(ct).ConfigureAwait(true);
                if (ct.IsCancellationRequested || _roomServer != LobbyApi.BaseUrl) return;
                SetState(connected ? ConnState.Connected : ConnState.Disconnected, connected ? "" : "心跳失败");
            }
            catch (Exception ex)
            {
                App.AppendErrorLog("LobbyHeartbeat", ex);
                if (!ct.IsCancellationRequested && _roomServer == LobbyApi.BaseUrl)
                    SetState(ConnState.Disconnected, "心跳失败");
            }
            finally
            {
                _heartbeating = false;
            }
        }

        private void SetState(ConnState state, string error)
        {
            if (State == state && LastError == error) return;
            State = state;
            LastError = error;
            StateChanged?.Invoke(state, error);
        }
    }
}
