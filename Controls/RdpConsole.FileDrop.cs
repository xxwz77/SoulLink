using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using SoulLink.Services;

namespace SoulLink.Controls
{
    public sealed partial class RdpConsole
    {
        // MS TSC ActiveX event interface and DISPIDs from mstscax.dll's type library.
        private static readonly Guid RdpEventInterface = new("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");
        private const int RdpDisconnectedEvent = 4;
        private const int RdpDesktopResizedEvent = 12;
        private const int RdpAutoReconnectedEvent = 33;

        private sealed record FileDropSession(string UserName, int Id, int Generation);

        private FileDropSession? _fileDropSession;
        private Action<int>? _fileDropDisconnected;
        private Action<int, int>? _fileDropDesktopResized;
        private Action? _fileDropReconnected;
        private (int width, int height) _fileDropRemoteSize;
        private int _fileDropTransportVersion;
        private bool _fileDropInProgress;

        private static bool FileDropEnabled => RdpFileDropModule.Current.Enabled;

        private void UpdateFileDropRegistration(bool forceDisabled = false)
        {
            if (_disposed || _ocx is not object ocx) return;

            bool enable = !forceDisabled && FileDropEnabled;
            try
            {
                if (!enable)
                {
                    RdpFileDropPortal.SetRegistered(this, false);
                    if (_fileDropDisconnected != null) DetachFileDropEvents();
                    return;
                }

                if (_fileDropDisconnected == null)
                {
                    _fileDropDisconnected = _ => InvalidateFileDropTransport();
                    _fileDropDesktopResized = (width, height) =>
                    {
                        if (_fileDropRemoteSize != (width, height)) _fileDropTransportVersion++;
                        _fileDropRemoteSize = (width, height);
                    };
                    _fileDropReconnected = InvalidateFileDropTransport;
                    ComEventsHelper.Combine(ocx, RdpEventInterface, RdpDisconnectedEvent, _fileDropDisconnected);
                    ComEventsHelper.Combine(ocx, RdpEventInterface, RdpDesktopResizedEvent, _fileDropDesktopResized);
                    ComEventsHelper.Combine(ocx, RdpEventInterface, RdpAutoReconnectedEvent, _fileDropReconnected);
                }

                // AxHost rejects WinForms drag/drop. Explorer uses the ordinary-privilege drop portal.
                RdpFileDropPortal.SetRegistered(this, true);
            }
            catch (Exception ex)
            {
                RdpFileDropPortal.SetRegistered(this, false);
                DetachFileDropEvents();
                string reason = "无法注册 RDP 拖放事件（" + ex.Message + "）";
                RdpFileDropPortal.ReportRegistrationFailure(reason);
                ReportFileDropFailure(reason);
            }
        }

        private void InvalidateFileDropTransport()
        {
            _fileDropTransportVersion++;
            _fileDropRemoteSize = default;
        }

        private void DetachFileDropEvents()
        {
            InvalidateFileDropTransport();
            if (_ocx is object ocx)
            {
                RemoveFileDropEvent(ocx, RdpDisconnectedEvent, _fileDropDisconnected);
                RemoveFileDropEvent(ocx, RdpDesktopResizedEvent, _fileDropDesktopResized);
                RemoveFileDropEvent(ocx, RdpAutoReconnectedEvent, _fileDropReconnected);
            }
            _fileDropDisconnected = null;
            _fileDropDesktopResized = null;
            _fileDropReconnected = null;
        }

        private static void RemoveFileDropEvent(object ocx, int dispatchId, Delegate? handler)
        {
            if (handler == null) return;
            try { ComEventsHelper.Remove(ocx, RdpEventInterface, dispatchId, handler); }
            catch (Exception ex) { Debug("释放 RDP 文件拖放事件失败：" + ex.Message); }
        }

        private static bool IsFileDropAccount(string user, string expected)
            => string.Equals(SessionService.BareName(user), SessionService.BareName(expected),
                StringComparison.OrdinalIgnoreCase);

        private async Task BindFileDropSessionAsync(string accountName, string loginName, string host, int sessionId, int generation)
        {
            // The copy service works in this machine's Windows session namespace.
            if (sessionId <= 0 || !await RdpSessionOperation.IsVerifiedFileDropHostAsync(host)
                || _disposed || ConnectionGeneration != generation || Account is not { } account
                || !MatchesConnectedTarget(account))
                return;
            var actual = WtsSessionQuery.AccountForSession(sessionId);
            if (string.IsNullOrEmpty(actual.User) || string.IsNullOrEmpty(actual.Domain)
                || !MatchesFileDropWindowsAccount(loginName, actual)
                || !MatchesFileDropWindowsAccount(accountName, actual)) return;

            _fileDropSession = new FileDropSession(accountName, sessionId, generation);
        }

        private static bool MatchesFileDropWindowsAccount(string configured, (string User, string Domain) actual)
        {
            int separator = configured.LastIndexOf('\\');
            string domain = separator < 0 ? Environment.MachineName : configured[..separator];
            if (domain == ".") domain = Environment.MachineName;
            return string.Equals(domain, actual.Domain, StringComparison.OrdinalIgnoreCase)
                && string.Equals(configured[(separator + 1)..], actual.User, StringComparison.OrdinalIgnoreCase);
        }

        private bool FileDropSurfaceReady(FileDropSession session)
            => FileDropEnabled && IsHotkeySurfaceReady
                && !_fullScreenViewportPending && !_captured && _fileDropDisconnected != null
                && ReferenceEquals(_fileDropSession, session)
                && session.Generation == ConnectionGeneration
                && Account is { } account && string.Equals(account.UserName, session.UserName, StringComparison.OrdinalIgnoreCase)
                && MatchesConnectedTarget(account);

        internal bool TryAcceptExplorerFileDrop(RdpFileDropPortalRequest request)
        {
            IntPtr viewport = NativeViewportHandle;
            var main = new IntPtr(request.Window);
            if (!RdpFileDropViewport.OwnsWindow(viewport, main)) return false;
            if (!FileDropEnabled) return true;
            if (_fileDropInProgress)
                ReportFileDropFailure("请等当前的文件复制结束再重试。", showMessage: true);
            else if (_fileDropSession is not { } session)
                ReportFileDropFailure("需要通过本机地址连接已核实的 Windows 账号。请检查账号配置和会话状态。", showMessage: true);
            else if (!FileDropSurfaceReady(session))
                ReportFileDropFailure("请先进入已连接的 RDP 画面，解锁并退出键鼠捕获，再拖入文件。", showMessage: true);
            else
                QueueFileDrop(session, viewport, main, request);
            return true;
        }

        internal void ReportFileDropFailure(string reason, bool showMessage = false)
        {
            LogBus.Warn("RDP 文件拖放未接收", reason);
            if (showMessage && !Dispatcher.HasShutdownStarted)
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (FileDropEnabled && !_disposed && IsVisible && _ownerWindow is { IsVisible: true } owner)
                        MessageBox.Show(owner, reason, "RDP 文件拖放", MessageBoxButton.OK, MessageBoxImage.Warning);
                }));
        }

        private void QueueFileDrop(FileDropSession session, IntPtr viewport, IntPtr main, RdpFileDropPortalRequest request)
        {
            var desktopSize = ReadFileDropDesktopSize();
            var screenPoint = new RdpFileDropViewport.Point(request.X, request.Y);
            RdpFileDropViewport.Point point;
            bool smartSizing;
            try
            {
                smartSizing = _ocx is object && (bool)_ocx.AdvancedSettings2.SmartSizing;
                if (!RdpFileDropViewport.TryGetRemotePoint(viewport, main, screenPoint,
                    desktopSize.width, desktopSize.height, smartSizing, out point))
                {
                    ReportFileDropFailure("未找到有效的画面落点，请在远程桌面内容上松手。", showMessage: true);
                    return;
                }
            }
            catch (Exception ex)
            {
                ReportFileDropFailure("无法读取 RDP 画面坐标（" + ex.Message + "）", showMessage: true);
                return;
            }
            int transportVersion = _fileDropTransportVersion;
            object? moduleSession = RemoteLink.DesktopPluginSession;
            _fileDropInProgress = true;
            _ = CopyFileDropAsync(session, transportVersion, viewport, main, desktopSize, screenPoint,
                point, smartSizing, request.Paths, moduleSession);
        }

        private async Task CopyFileDropAsync(FileDropSession session, int transportVersion, IntPtr viewport, IntPtr main,
            (int width, int height) desktopSize, RdpFileDropViewport.Point screenPoint, RdpFileDropViewport.Point point,
            bool smartSizing, string[] paths, object? moduleSession)
        {
            // Transfer checks can run on a worker. ActiveX and WPF state belong to the UI thread.
            bool StillCurrent()
            {
                bool Check() => FileDropSurfaceReady(session) && viewport == NativeViewportHandle
                    && RdpFileDropViewport.OwnsWindow(viewport, main)
                    && ReferenceEquals(moduleSession, RemoteLink.DesktopPluginSession)
                    && transportVersion == _fileDropTransportVersion && desktopSize == ReadFileDropDesktopSize();
                if (Dispatcher.CheckAccess()) return Check();
                if (Dispatcher.HasShutdownStarted) return false;
                try { return Dispatcher.Invoke(Check, DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(2)); }
                catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { return false; }
            }

            Task<bool>? confirmation = null;
            Task<bool> ConfirmDestination(string destination, CancellationToken token)
                => confirmation = Dispatcher.InvokeAsync(() =>
                {
                    token.ThrowIfCancellationRequested();
                    if (!StillCurrent() || _ownerWindow is not { IsVisible: true } owner || _ocx is null ||
                        smartSizing != (bool)_ocx.AdvancedSettings2.SmartSizing ||
                        !RdpFileDropViewport.TryGetRemotePoint(viewport, main, screenPoint, desktopSize.width,
                            desktopSize.height, smartSizing, out var currentPoint) || currentPoint != point)
                        throw new OperationCanceledException();

                    string first = Path.GetFileName(Path.TrimEndingDirectorySeparator(paths[0]));
                    if (first.Length > 120) first = first[..120] + "…";
                    first = new string(first.Select(c => char.IsControl(c)
                        || char.GetUnicodeCategory(c) == UnicodeCategory.Format ? '�' : c).ToArray());
                    string items = paths.Length == 1 ? first : first + $" 等 {paths.Length} 项";
                    return MessageBox.Show(owner, $"将 {items} 复制到 {session.UserName} 的以下目录？\n\n{destination}",
                        "RDP 文件拖放", MessageBoxButton.OKCancel, MessageBoxImage.Question,
                        MessageBoxResult.Cancel) == MessageBoxResult.OK;
                }, DispatcherPriority.Normal, token).Task;

            async Task WaitForDialogAsync()
            {
                if (confirmation == null) return;
                try { await confirmation; }
                catch { } // The transfer already handles cancellation and confirmation errors.
            }

            try
            {
                if (!StillCurrent() || _ownerWindow is not { IsVisible: true })
                    throw new OperationCanceledException();
                string? destination = await RdpFileDropTransfer.CopyAsync(session.UserName, session.Id,
                    point.X, point.Y, paths, StillCurrent, ConfirmDestination);
                if (destination != null) LogBus.Ok("RDP 文件复制完成", session.UserName + " · " + destination);
            }
            catch (OperationCanceledException)
            {
                ReportFileDropFailure(FileDropEnabled ? "画面或会话已变化，文件复制已取消。" : "文件拖放已关闭，文件复制已取消。");
            }
            catch (Exception ex)
            {
                LogBus.Warn("RDP 文件复制未完成", session.UserName + " · " + ex.Message);
                await WaitForDialogAsync();
                if (!_disposed && _ownerWindow is { IsVisible: true } owner)
                    MessageBox.Show(owner, ex.Message, "RDP 文件复制未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                await WaitForDialogAsync();
                _fileDropInProgress = false;
            }
        }

        private (int width, int height) ReadFileDropDesktopSize()
        {
            if (_fileDropRemoteSize is { width: > 0, height: > 0 }) return _fileDropRemoteSize;
            try
            {
                if (_ocx != null) return ((int)_ocx.DesktopWidth, (int)_ocx.DesktopHeight);
            }
            catch (Exception ex) { Debug("读取 RDP 远端画面尺寸失败：" + ex.Message); }
            return default;
        }

    }
}
