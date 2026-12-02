using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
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

        private static bool FileDropEnabled => ExperimentalModule.Enabled && App.Config.Settings.RdpFileDropEnabled;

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
                    _fileDropDesktopResized = (width, height) => _fileDropRemoteSize = (width, height);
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
                LogBus.Warn("RDP 文件拖放暂不可用", ex.Message);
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

        private void BindFileDropSession(string accountName, string loginName, string host, int sessionId)
        {
            // The copy service works in this machine's Windows session namespace.
            if (sessionId <= 0 ||
                !(string.Equals(host.Trim(), "localhost", StringComparison.OrdinalIgnoreCase)
                  || (IPAddress.TryParse(host.Trim(), out var address) && IPAddress.IsLoopback(address))))
                return;
            var actual = WtsSessionQuery.AccountForSession(sessionId);
            if (string.IsNullOrEmpty(actual.User) || string.IsNullOrEmpty(actual.Domain)
                || !MatchesFileDropWindowsAccount(loginName, actual)
                || !MatchesFileDropWindowsAccount(accountName, actual)) return;

            _fileDropSession = new FileDropSession(accountName, sessionId, ConnectionGeneration);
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
                && string.Equals(Account?.UserName, session.UserName, StringComparison.OrdinalIgnoreCase)
                && IsConnected;

        internal bool TryAcceptExplorerFileDrop(RdpFileDropPortalRequest request)
        {
            IntPtr view = NativeViewportHandle;
            if (view == IntPtr.Zero || new IntPtr(request.Window) != FindWindowEx(view, IntPtr.Zero, "UIMainClass", null))
                return false;
            if (_fileDropSession is not { } session
                || !TryQueueFileDrop(session, new ScreenPoint { X = request.X, Y = request.Y }, request.Paths))
                LogBus.Warn("RDP 文件拖放未接收", "请在本机已连接且已解锁的 RDP 画面内松手。");
            return true;
        }

        private bool TryQueueFileDrop(FileDropSession session, ScreenPoint point, string[] paths)
        {
            if (_fileDropInProgress || !FileDropSurfaceReady(session)
                || !TryMapFileDropPoint(point, out var remotePoint, out var desktopSize)) return false;
            int transportVersion = _fileDropTransportVersion;
            IntPtr viewport = NativeViewportHandle;
            object? moduleSession = RemoteLink.DesktopPluginSession;
            _fileDropInProgress = true;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                _ = CopyFileDropAsync(session, transportVersion, viewport, desktopSize, remotePoint, paths, moduleSession)));
            return true;
        }

        private async Task CopyFileDropAsync(FileDropSession session, int transportVersion, IntPtr viewport,
            (int width, int height) desktopSize, ScreenPoint point, string[] paths, object? moduleSession)
        {
            // Transfer checks can run on a worker. ActiveX and WPF state belong to the UI thread.
            bool StillCurrent()
            {
                bool Check() => FileDropSurfaceReady(session) && viewport == NativeViewportHandle
                    && ReferenceEquals(moduleSession, RemoteLink.DesktopPluginSession)
                    && transportVersion == _fileDropTransportVersion && desktopSize == ReadFileDropDesktopSize();
                if (Dispatcher.CheckAccess()) return Check();
                if (Dispatcher.HasShutdownStarted) return false;
                try { return Dispatcher.Invoke(Check); }
                catch (OperationCanceledException) { return false; }
            }

            try
            {
                if (!StillCurrent() || _ownerWindow is not { IsVisible: true } owner) return;
                // The ordinary-privilege drop process proposes a cross-account copy for the user to authorize.
                string first = Path.GetFileName(Path.TrimEndingDirectorySeparator(paths[0]));
                if (first.Length > 120) first = first[..120] + "…";
                first = new string(first.Select(c => char.IsControl(c)
                    || char.GetUnicodeCategory(c) == UnicodeCategory.Format ? '�' : c).ToArray());
                string items = paths.Length == 1 ? first : first + $" 等 {paths.Length} 项";
                if (MessageBox.Show(owner, $"将 {items} 复制到 {session.UserName} 的画面落点？",
                    "RDP 文件拖放", MessageBoxButton.OKCancel, MessageBoxImage.Question,
                    MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
                if (!StillCurrent()) return;
                string destination = await RdpFileDropTransfer.CopyAsync(session.UserName, session.Id,
                    point.X, point.Y, paths, StillCurrent);
                LogBus.Ok("RDP 文件复制完成", session.UserName + " · " + destination);
            }
            catch (OperationCanceledException)
            {
                LogBus.Warn("RDP 文件复制已取消", session.UserName + (FileDropEnabled
                    ? " · 画面或会话已变化。" : " · 文件拖放已关闭。"));
            }
            catch (Exception ex)
            {
                LogBus.Warn("RDP 文件复制未完成", session.UserName + " · " + ex.Message);
                if (!_disposed && _ownerWindow is { IsVisible: true } owner)
                    MessageBox.Show(owner, ex.Message, "RDP 文件复制未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally { _fileDropInProgress = false; }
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

        private bool TryMapFileDropPoint(ScreenPoint point, out ScreenPoint remote,
            out (int width, int height) desktopSize)
        {
            remote = default;
            desktopSize = ReadFileDropDesktopSize();
            if (desktopSize.width <= 0 || desktopSize.height <= 0 || _ocx == null) return false;
            if (!TryGetFileDropSurface(point, out var container, out var renderer)) return false;

            bool smartSizing = (bool)_ocx.AdvancedSettings2.SmartSizing;
            if (smartSizing)
            {
                remote.X = (int)((long)(point.X - renderer.Left) * desktopSize.width / renderer.Width);
                remote.Y = (int)((long)(point.Y - renderer.Top) * desktopSize.height / renderer.Height);
            }
            else
            {
                // Without SmartSizing the UI container is positioned by the ActiveX
                // scroll bars and represents the 1:1 remote desktop origin.
                remote.X = point.X - container.Left;
                remote.Y = point.Y - container.Top;
            }
            return remote.X >= 0 && remote.X < desktopSize.width && remote.Y >= 0 && remote.Y < desktopSize.height;
        }

        private bool TryGetFileDropSurface(ScreenPoint point, out FileDropRect container, out FileDropRect renderer)
        {
            container = default;
            renderer = default;
            IntPtr root = NativeViewportHandle;
            if (root == IntPtr.Zero || !GetWindowRect(root, out var viewport) || !viewport.Contains(point))
                return false;

            IntPtr main = FindWindowEx(root, IntPtr.Zero, "UIMainClass", null);
            if (main == IntPtr.Zero) return false;
            IntPtr inputArea = FindWindowEx(main, IntPtr.Zero, "UIContainerClass", null);
            IntPtr hit = WindowFromPoint(point);
            if (inputArea == IntPtr.Zero || hit == IntPtr.Zero
                || (hit != inputArea && !IsChild(inputArea, hit))
                || !GetWindowRect(inputArea, out container) || !container.Contains(point)) return false;

            // mstscax can keep an inactive software renderer next to the visible
            // renderer. Use the visible output surface to exclude margins and scrollbars.
            IntPtr output = FindWindowEx(inputArea, IntPtr.Zero, "OPContainerClass", null);
            if (output == IntPtr.Zero) return false;
            for (IntPtr window = FindWindowEx(output, IntPtr.Zero, "OPWindowClass", null);
                window != IntPtr.Zero;
                window = FindWindowEx(output, window, "OPWindowClass", null))
            {
                if (IsWindowVisible(window) && GetWindowRect(window, out renderer) && renderer.Contains(point)) return true;
            }
            return false;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileDropRect
        {
            public int Left, Top, Right, Bottom;
            public readonly int Width => Right - Left;
            public readonly int Height => Bottom - Top;
            public readonly bool Contains(ScreenPoint point)
                => point.X >= Left && point.X < Right && point.Y >= Top && point.Y < Bottom;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? windowName);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr window, out FileDropRect rect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr window);
    }
}
