using System.Runtime.InteropServices;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class GameWindow
{
    // The capture source stays the game HWND. This click-through window never
    // activates and only the presentation thread owns its HWND and GDI handles.
    internal sealed partial class NavigationOverlay : IDisposable
    {
        private readonly GameWindow _owner;
        private readonly AutoResetEvent _wake = new(false);
        private readonly object _gate = new();
        private readonly Thread _thread;
        private volatile bool _stop, _pathRendered;
        internal enum Mark { None, Turn, Strategy, Finish, Pickup }
        private sealed record RunStatus(string Title, string[] Rows, string Metrics, string Gpu = "GPU 显存采样中");
        private RunStatus _status = new("轻量执行器", [], "正在采样");
        private sealed record Frame(Point[] Line, int FeetY, int SpanPixels, SceneObstacle[] Obstacles,
            SceneEntity[] Entities, long At, ScenePreview? Upcoming = null, ScenePreview? Current = null,
            RunStatus? Status = null, Tracker? Map = null)
        {
            internal long Expires => At + 350;
            internal bool Fresh(long now) => now >= At && now < Expires;

            // The sensor hands off immutable observations. Timestamps and
            // confidence may advance without changing any displayed pixels.
            internal bool SameScene(Frame other)
            {
                if (Status != other.Status || Map != other.Map || Current != other.Current || Upcoming != other.Upcoming || FeetY != other.FeetY || SpanPixels != other.SpanPixels ||
                    Obstacles.Length != other.Obstacles.Length || Entities.Length != other.Entities.Length ||
                    !Line.AsSpan().SequenceEqual(other.Line)) return false;
                for (int i = 0; i < Obstacles.Length; i++)
                    if (Obstacles[i].Bounds != other.Obstacles[i].Bounds ||
                        !Obstacles[i].Contour.AsSpan().SequenceEqual(other.Obstacles[i].Contour)) return false;
                for (int i = 0; i < Entities.Length; i++)
                {
                    var a = Entities[i];
                    var b = other.Entities[i];
                    if (a.Bounds != b.Bounds || a.IsUi != b.IsUi || a.Identified != b.Identified ||
                        a.Monster != b.Monster || a.Name != b.Name || a.Role != b.Role) return false;
                }
                return true;
            }
        }

        private volatile Frame? _latest;
        internal bool PathRendered => _pathRendered;

        public NavigationOverlay(GameWindow owner)
        {
            _owner = owner;
            _thread = new Thread(Run) { IsBackground = true, Name = "Navigation overlay" };
            _thread.Start();
        }

        public void Begin(string title)
        {
            lock (_gate)
            {
                if (_stop) return;
                _pathRendered = false;
                _latest = null;
                _tracker = null;
                _status = _status with { Title = string.IsNullOrWhiteSpace(title) ? "地图追踪" : title, Rows = ["准备路线"] };
                _wake.Set();
            }
        }

        public void Log(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            value = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (value.Length > 128) value = value[..128];
            lock (_gate)
            {
                if (_stop || _status.Rows.LastOrDefault() == value) return;
                _status = _status with { Rows = _status.Rows.Append(value).TakeLast(3).ToArray() };
                _wake.Set();
            }
        }

        // No prediction or extension of an old frame during a temporary loss.
        public void HoldPath() => EndObservation();

        public void ClearPath()
        {
            lock (_gate)
            {
                if (_stop) return;
                EndObservation();
                if (_latest == null) return;
                _latest = null;
                _wake.Set();
            }
        }

        internal void Present(Point[] line, int feetY, int spanPixels, SceneObstacle[] obstacles,
            SceneEntity[] entities, long at, ScenePreview? upcoming = null, ScenePreview? current = null)
        {
            lock (_gate)
            {
                if (_stop || _latest?.At > at) return;
                _latest = new(line, feetY, spanPixels, obstacles, entities, at, upcoming, current);
                _wake.Set();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_stop) return;
                _stop = true;
                _wake.Set();
            }
            _thread.Join();
            _wake.Dispose();
        }

        private bool InFront() => !_owner._focusLost && !_owner._disposed && !_owner._ct.IsCancellationRequested
            && GetForegroundWindow() == _owner._window && !IsIconic(_owner._window);

        private void Run()
        {
            nint hwnd = 0;
            try
            {
                using var dpi = new DpiScope();
                hwnd = CreateWindowExW(0x080800A8, "STATIC", "", 0x80000000, 0, 0, 1, 1, 0, 0, 0, 0);
                if (hwnd == 0) return;
                using var canvas = new Canvas();
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                using var gpu = new WorkerGpuMemory();
                long started = Environment.TickCount64, sampled = started;
                var cpu = process.TotalProcessorTime;
                nint[] handles = [_wake.SafeWaitHandle.DangerousGetHandle()];
                long expires = 0;
                NativePoint lastOrigin = default;
                Frame? visible = null;
                Rect previousClient = default;
                while (!_stop)
                {
                    long now = Environment.TickCount64;
                    uint timeout = (uint)Math.Clamp(Math.Min(expires, sampled + 1000) - now, 0, 350);
                    var signal = MsgWaitForMultipleObjects(1, handles, false, timeout, 0x04ff);
                    if (_stop || signal == uint.MaxValue) break;
                    while (PeekMessageW(out var msg, 0, 0, 0, 1))
                    {
                        if (msg.Id == 18) return;
                        DispatchMessageW(ref msg);
                    }
                    long tick = Environment.TickCount64;
                    if (tick - sampled >= 1000)
                    {
                        process.Refresh();
                        var total = process.TotalProcessorTime;
                        double load = 100 * (total - cpu).TotalMilliseconds / ((tick - sampled) * Environment.ProcessorCount);
                        string metrics = $"CPU {load:F1}%   内存 {process.WorkingSet64 / 1048576d:F0} MB   已运行 {(tick - started) / 1000} 秒";
                        string memory = gpu.Read(tick);
                        lock (_gate) _status = _status with { Metrics = metrics, Gpu = memory };
                        sampled = tick;
                        cpu = total;
                    }
                    if (InFront())
                    {
                        Frame view;
                        lock (_gate)
                        {
                            if (_tracker is { Live: true } t && !t.Fresh(tick)) EndObservation();
                            view = (_latest is { } scene && scene.Fresh(tick) ? scene :
                                new Frame([], 0, 0, [], [], tick)) with { Status = _status, Map = _tracker };
                        }
                        var (rect, origin) = _owner.ClientBounds();
                        if (rect.Width >= 480 && rect.Height >= 270)
                        {
                            bool unchanged = visible != null && rect == previousClient &&
                                origin.X == lastOrigin.X && origin.Y == lastOrigin.Y && view.SameScene(visible);
                            if ((unchanged || canvas.Paint(view, rect.Width, rect.Height)) && !_stop && InFront() &&
                                (unchanged || canvas.Publish(hwnd, origin)))
                            {
                                if (visible == null) ShowWindow(hwnd, 8);
                                if (!_pathRendered && canvas.HasPath && IsWindowVisible(hwnd)) _pathRendered = true;
                                visible = view;
                                expires = view.Expires;
                                if (view.Map is { Live: true } map) expires = Math.Min(expires, map.At + 650);
                                lastOrigin = origin;
                                previousClient = rect;
                                continue;
                            }
                            // A skipped publish must not hide the previous map
                            // while the target still owns the foreground.
                            if (visible != null && !_stop && InFront() && rect == previousClient &&
                                origin.X == lastOrigin.X && origin.Y == lastOrigin.Y)
                            {
                                expires = tick + 40;
                                continue;
                            }
                        }
                    }
                    if (visible != null) ShowWindow(hwnd, 0);
                    canvas.ResetLayout();
                    visible = null;
                    expires = tick + 350;
                }
            }
            catch (Exception)
            {
                // Optional display failures cannot take down the movement/input worker.
            }
            finally { if (hwnd != 0) DestroyWindow(hwnd); }
        }

        // Offline verification uses exactly the same premultiplied BGRA pixels,
        // without a GameWindow, input, capture or desktop window.
        internal static Mat Preview(Point[] line, int feetY, int spanPixels, SceneObstacle[] obstacles,
            SceneEntity[] entities, ScenePreview? upcoming = null, ScenePreview? current = null)
        {
            using var canvas = new Canvas();
            var frame = new Frame(line, feetY, spanPixels, obstacles, entities, 0, upcoming, current);
            canvas.Paint(frame, Width, Height);
            return canvas.Snapshot();
        }

        internal static void Verify()
        {
            Canvas.VerifyMotion();
            VerifyPanels();
            using var blank = Preview([], 804, 488, [], []);
            if (Cv2.Norm(blank) != 0) throw new InvalidDataException("空场景仍有覆盖。");

            Point[] contour = [new(1230, 620), new(1280, 610), new(1330, 696),
                new(1329, 743), new(1290, 734), new(1220, 748), new(1202, 682)];
            SceneObstacle obstacle = new(contour, Cv2.BoundingRect(contour), .5, .2, .3, .95);
            using var scene = Preview([new(960, 804), new(1500, 641)], 804, 488, [obstacle], []);
            byte Alpha(int x, int y) => scene.At<Vec4b>(y, x).Item3;
            if (Alpha(984, 797) != 0 || Alpha(1100, 761) == 0 || Alpha(1400, 671) != 0 ||
                Alpha(1202, 682) == 0 || Alpha(1210, 624) != 0)
                throw new InvalidDataException("地面线遮挡或近景轮廓错误。");
            foreach (var p in scene.AsSpan<Vec4b>())
                if (p.Item0 > p.Item3 || p.Item1 > p.Item3 || p.Item2 > p.Item3)
                    throw new InvalidDataException("透明图层颜色未正确预乘。");

            var item = new SceneEntity("甜甜花", new(1210, 415, 76, 24), false, .97) { IsUi = true, Identified = true };
            var duplicate = item with { Bounds = new(1210, 487, 76, 24) };
            var unknown = new SceneEntity("未知怪物", new(971, 456, 120, 8), true, .72);
            using var merged = Preview([], 804, 488, [], [item, duplicate, unknown]);
            using var solo = Preview([], 804, 488, [], [item]);
            using var field = new Mat(merged, new Rect(0, 0, item.Bounds.Right, Height));
            if (Cv2.Norm(merged, solo) != 0 || Cv2.Norm(solo) == 0 || Cv2.Norm(field) != 0)
                throw new InvalidDataException("标签重复、误报或界面提示被移入了场景。");
        }

        [DllImport(User)] private static extern bool IsWindowVisible(nint hwnd);
        [StructLayout(LayoutKind.Sequential)] private struct Message
        {
            internal nint Window;
            internal uint Id;
            internal nint W,L;
            internal uint Time;
            internal NativePoint At;
            internal uint Private;
        }
        private const string User="user32", Gdi="gdi32";
        [DllImport(User,CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern nint CreateWindowExW(uint ex,string cls,string title,uint style,int x,int y,int w,int h,nint owner,nint menu,nint instance,nint param);
        [DllImport(User)] private static extern bool DestroyWindow(nint hwnd);
        [DllImport(User)] private static extern bool ShowWindow(nint hwnd,int cmd);
        [DllImport(User)] private static extern uint MsgWaitForMultipleObjects(uint count,nint[] handles,bool all,uint timeout,uint mask);
        [DllImport(User)] private static extern bool PeekMessageW(out Message msg,nint hwnd,uint lo,uint hi,uint flags);
        [DllImport(User)] private static extern nint DispatchMessageW(ref Message msg);
        [DllImport(User)] private static extern bool UpdateLayeredWindow(nint hwnd,nint dest,ref NativePoint pos,ref NativePoint size,nint dc,ref NativePoint src,uint key,ref int blend,uint flags);
        [DllImport(User,CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern int DrawTextW(nint dc,string text,int len,ref NativeRect rect,uint format);
        [DllImport(Gdi)] private static extern nint CreateCompatibleDC(nint dc);
        [DllImport(Gdi)] private static extern bool DeleteDC(nint dc);
        [DllImport(Gdi)] private static extern nint CreateDIBSection(nint dc,int[] info,int usage,out nint pixels,nint section,uint offset);
        [DllImport(Gdi)] private static extern nint SelectObject(nint dc,nint obj);
        [DllImport(Gdi)] private static extern bool DeleteObject(nint obj);
        [DllImport(Gdi)] private static extern int SetBkMode(nint dc,int mode);
        [DllImport(Gdi)] private static extern uint SetTextColor(nint dc,uint color);
        [DllImport(Gdi)] private static extern bool GdiFlush();
        [DllImport(Gdi,CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern nint CreateFontW(int height,int width,int angle,int orientation,int weight,uint italic,uint underline,uint strike,uint charset,uint output,uint clip,uint quality,uint family,string name);
    }
}
