using System;
using System.Threading.Tasks;

namespace SoulLink.Services;

// The flow may continue as soon as the tab accepts a request. Keep its authorization
// alive until the window has verified the picture and the corresponding Windows login.
internal sealed class NativeAutomationLogin(bool reconnect, int waitSeconds, Func<bool> authorize)
{
    private readonly TaskCompletionSource<(bool ok, string msg)> _result =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Func<bool>? _pending = authorize;
    private long _deadline = long.MaxValue;

    internal bool Current() => _pending == null ||
        Environment.TickCount64 < _deadline && RdpSessionOperation.IsAuthorized(_pending);

    internal Task<(bool ok, string msg)> RunAsync(Func<Task<(bool ok, string msg)>> connect, Action<bool> completed)
    {
        _ = ObserveAsync();
        return _result.Task;

        async Task ObserveAsync()
        {
            (bool ok, string msg) result;
            try { result = await connect(); }
            catch (Exception ex)
            {
                result = (false, "自动化连接 SoulLink RDP 失败（" + ex.GetType().Name + "）。");
            }
            if (result.ok) _pending = null;
            else _deadline = 0;
            if (!_result.TrySetResult(result)) completed(result.ok);
        }
    }

    internal (bool ok, string msg)? CheckExisting(RdpSessionOperation.Session? session, bool matchingPicture)
    {
        if (!Current()) return (false, "自动化或目标配置已更改。");
        if (session == null && reconnect) return (false, RdpReconnectSession.NoExistingLogin);
        if (session is not { State: "Active" }) return null;
        return reconnect && !matchingPicture
            ? (false, "目标 Windows 会话正在使用中，未接管已有连接。")
            : (true, "目标 Windows 会话已上线，未重复连接。");
    }

    internal void BeginOpening() =>
        _deadline = Environment.TickCount64 + (!reconnect && waitSeconds > 0 ? waitSeconds * 1000L : 35000L);

    internal void Submitted()
    {
        if (!reconnect && waitSeconds <= 0 && Current())
            _result.TrySetResult((true, "已提交 SoulLink RDP 登录请求，尚未确认会话上线。"));
    }
}
