using System.Runtime.InteropServices;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class GameWindow
{
    // A separate non-activating window. WGC captures only the game.
    internal sealed class NavigationOverlay : IDisposable
    {
        private readonly GameWindow _owner;
        private readonly AutoResetEvent _wake = new(false);
        private readonly object _gate = new();
        private readonly Thread _thread;
        private volatile bool _stop;
        internal enum Mark { None, Turn, Strategy, Finish, Pickup }
        private record Frame(string Title, string[] Rows, Point[] Line, Point[] Trail, (Point At, Mark Kind)[] Targets, string[] Speeds,
            Point[]? Plan = null, Point[]? Done = null, bool Estimated = false, bool Stale = false);
        private Frame _frame = new("", [], [], [], [], []);
        public NavigationOverlay(GameWindow owner)
        {
            _owner = owner;
            _thread = new Thread(Run) { IsBackground = true, Name = "Navigation overlay" };
            _thread.Start();
        }
        private volatile bool _pathRendered;
        internal bool PathRendered => _pathRendered;
        public void Begin(string title)
        {
            lock (_gate) _frame = new(string.IsNullOrWhiteSpace(title) ? "地图追踪" : title, ["准备路线"], [], [], [], []);
            _wake.Set();
        }
        public void Log(string value)
        {
            lock (_gate)
            {
                if (value.Contains(" · 冷却 ") && value.Contains(" · 可补 "))
                {
                    var parts = value.Split(" · ");
                    value = parts[1] + "  " + parts[2].Split('.')[0];
                }
                var rows = _frame.Rows;
                if (rows.LastOrDefault() == value) return;
                _frame = _frame with { Rows = rows.Append(value).TakeLast(3).ToArray() };
            }
            _wake.Set();
        }
        public void ClearPath()
        {
            lock (_gate) if (_frame.Line.Length == 0) return;
            Draw([], [], [], [], [], [], false);
        }
        public void HoldPath()
        {
            lock (_gate)
            {
                if (_frame.Line.Length == 0 || _frame.Stale) return;
                _frame = _frame with { Stale = true };
            }
            _wake.Set();
        }
        public void Draw(Point[] line, Point[] trail, (Point,Mark)[] targets, string[] speeds, Point[] plan, Point[] done, bool estimate)
        {
            lock (_gate) _frame = _frame with { Line = line, Trail = trail, Targets = targets, Speeds = speeds,
                Plan = plan, Done = done, Estimated = estimate, Stale = false };
            _wake.Set();
        }
        public void Dispose()
        {
            _stop = true;
            _wake.Set();
            _thread.Join();
            _wake.Dispose();
        }
        // All handles below are confined to the overlay thread.
        private readonly Dictionary<(int Height,int Weight),nint> _fonts = [];
        private Mat? _mask;
        private nint _dc, _bitmap, _old, _pixels;
        private int _width, _height;
        private void FreeCanvas()
        {
            _mask?.Dispose();
            _mask = null;
            foreach (var font in _fonts.Values) DeleteObject(font);
            _fonts.Clear();
            if (_old != 0) SelectObject(_dc,_old);
            if (_bitmap != 0) DeleteObject(_bitmap);
            if (_dc != 0) DeleteDC(_dc);
            _dc = _old = _bitmap = _pixels = 0;
            _width = _height = 0;
        }
        [DllImport(User)] private static extern bool IsWindowVisible(nint hwnd);

        private void Run()
        {
            nint hwnd = 0;
            try
            {
                using var dpi = new DpiScope();
                hwnd = CreateWindowExW(0x080800A8, "STATIC", "", 0x80000000,0,0,1,1,0,0,0,0);
                if (hwnd == 0) return;
                nint[] handles = [_wake.SafeWaitHandle.DangerousGetHandle()];
                long expires = 0;
                while (!_stop)
                {
                    uint timeout = expires == 0 ? uint.MaxValue : (uint)Math.Max(0, expires - Environment.TickCount64);
                    var signal = MsgWaitForMultipleObjects(1,handles,false,timeout,0x04ff);
                    if (_stop || signal == uint.MaxValue) break;
                    while (PeekMessageW(out var msg,0,0,0,1))
                    {
                        if (msg.Id == 18) return;
                        DispatchMessageW(ref msg);
                    }
                    if (signal == 1) continue;
                    if (signal is not (0 or 258) || _owner._focusLost || _owner._disposed || _owner._ct.IsCancellationRequested ||
                        GetForegroundWindow() != _owner._window || IsIconic(_owner._window))
                    {
                        ShowWindow(hwnd,0);
                        expires = 0;
                        continue;
                    }
                    Frame view;
                    lock (_gate)
                    {
                        if (signal == 258 && _frame.Line.Length > 0)
                        {
                            // No fresh fix during an action. Keep the last projection
                            // visible, but never present it as a live location.
                            if (_frame.Stale) { expires = Environment.TickCount64 + 2400; continue; }
                            _frame = _frame with { Stale = true };
                        }
                        view = _frame;
                    }
                    if (signal == 258 && view.Line.Length == 0)
                    {
                        ShowWindow(hwnd, 0);
                        expires = 0;
                        continue;
                    }
                    var (rect,origin) = _owner.ClientBounds();
                    if (view.Title.Length == 0 || rect.Width < 480 || rect.Height < 270) continue;
                    if (Render(hwnd, origin, rect.Width / 1920d, rect.Height / 1080d, view))
                    {
                        ShowWindow(hwnd, 8);
                        if (view.Line.Length > 1 && IsWindowVisible(hwnd)) _pathRendered = true;
                        expires = Environment.TickCount64 + 2400;
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or OpenCVException or System.ComponentModel.Win32Exception)
            {
                // Display failure must not disturb navigation or own input.
            }
            finally { FreeCanvas(); if (hwnd != 0) DestroyWindow(hwnd); }
        }

        private unsafe bool Render(nint hwnd, NativePoint origin, double sx, double sy, Frame frame)
        {
            int w = (int)Math.Ceiling(390*sx), h = (int)Math.Ceiling(378*sy);
            int X(int n) => (int)Math.Round(n*sx);
            int Y(int n) => (int)Math.Round(n*sy);
            int Stroke(int n) => Math.Max(1,X(n));
            Point Scale(Point p) => new(X(p.X),Y(p.Y));
            if (w != _width || h != _height)
            {
                FreeCanvas();
                _dc = CreateCompatibleDC(0);
                if (_dc == 0) return false;
                _bitmap = CreateDIBSection(_dc,[40,w,-h,0x200001,0,0,0,0,0,0],0,out _pixels,0,0);
                if (_bitmap == 0) return false;
                _old = SelectObject(_dc,_bitmap);
                _mask = new Mat(h,w,MatType.CV_8UC1,Scalar.White);
                Cv2.Circle(_mask,Scale(SeatVision.MiniMapCenter),Stroke(96),Scalar.Black,-1);
                Cv2.Circle(_mask,Scale(SeatVision.MiniMapCenter),Stroke(13),Scalar.White,-1);
                _width=w; _height=h;
            }
            var dc = _dc;
            var pixels = _pixels;
            {
                using var mat = Mat.FromPixelData(h,w,MatType.CV_8UC4,pixels);
                mat.SetTo(Scalar.All(0));
                void PathLine(Point[] points, int width, Scalar color)
                {
                    for (int i=1;i<points.Length;i++)
                        Cv2.Line(mat,Scale(points[i-1]),Scale(points[i]),color,Stroke(width),LineTypes.AntiAlias);
                }
                static Scalar Ink(string speed) => speed switch
                {
                    "sprint" => new Scalar(255,155,99,255),
                    "estimate" => new Scalar(75,184,255,255),
                    "stale" => new Scalar(120,190,244,230),
                    "precise" => new Scalar(61,152,255,255),
                    _ => new Scalar(227,240,43,255)
                };
                if (frame.Plan != null) PathLine(frame.Plan, 3, new(178, 152, 87, 193));
                PathLine(frame.Trail, 2, new(185, 90, 176, 201));
                if (frame.Done != null)
                {
                    PathLine(frame.Done, 6, new(41, 41, 41, 208));
                    PathLine(frame.Done, 4, new(170, 170, 170, 240));
                }
                PathLine(frame.Line,7,new(48,28,9,221));
                for (int j=1;j<frame.Line.Length;j++)
                    Cv2.Line(mat,Scale(frame.Line[j-1]),Scale(frame.Line[j]),Ink(frame.Stale ? "stale" : frame.Estimated ? "estimate" : frame.Speeds[j-1]),Stroke(4),LineTypes.AntiAlias);
                double next = 24;
                for (int i=1;i<frame.Line.Length;i++)
                {
                    var a = frame.Line[i-1]; var b = frame.Line[i];
                    double dx = b.X-a.X, dy = b.Y-a.Y, d = Math.Sqrt(dx*dx+dy*dy);
                    if (d < 1) continue;
                    for (;next <= d;next += 36)
                    {
                        Point At(double f,double l) => Scale(new(a.X+(int)Math.Round((dx*f-dy*l)/d),
                            a.Y+(int)Math.Round((dy*f+dx*l)/d)));
                        var tip = At(next+2,0);
                        foreach (int side in new[]{-3,3})
                            Cv2.Line(mat,At(next-2,side),tip,Scalar.All(255),Stroke(2),LineTypes.AntiAlias);
                    }
                    next -= d;
                }
                foreach (var (target,kind) in frame.Targets.OrderBy(t => t.Kind))
                {
                    var color = kind switch
                    {
                        Mark.Turn => new Scalar(184,93,255,255),
                        Mark.Strategy => new Scalar(45,220,255,255),
                        _ => new Scalar(107,245,69,255)
                    };
                    int radius = kind is Mark.Finish or Mark.Pickup ? 6 : 5;
                    if (kind == Mark.Pickup && Math.Abs(target.X-SeatVision.MiniMapCenter.X) <= 10 && Math.Abs(target.Y-SeatVision.MiniMapCenter.Y) <= 10)
                    {
                        Cv2.Circle(mat,Scale(SeatVision.MiniMapCenter),Stroke(16),color,Stroke(3),LineTypes.AntiAlias);
                        continue;
                    }
                    var center = Scale(target);
                    var dark = new Scalar(39,23,10,246);
                    Cv2.Circle(mat,center,Stroke(radius+2),dark,-1,LineTypes.AntiAlias);
                    if (kind == Mark.Strategy)
                    {
                        int d = Stroke(6);
                        Cv2.FillConvexPoly(mat,new Point[] { new(center.X-d,center.Y),new(center.X,center.Y-d),
                            new(center.X+d,center.Y),new(center.X,center.Y+d) },color,LineTypes.AntiAlias);
                    }
                    else Cv2.Circle(mat,center,Stroke(radius),color,-1,LineTypes.AntiAlias);
                    Cv2.Circle(mat,center,Stroke(kind == Mark.Pickup ? 3 : 2),dark,-1,LineTypes.AntiAlias);
                }
                mat.SetTo(Scalar.All(0),_mask!);
                int top = Y(243), end = Y(283+frame.Rows.Length*28);
                var pace = frame.Stale ? "stale" : frame.Estimated ? "estimate" : frame.Speeds.FirstOrDefault() ?? "";
                var accent = Ink(pace);
                var navy = new Scalar(38,22,10,206);
                // Clipped corners, slim header and a single live pace readout.
                Point[] panel = [new(X(29),top),new(X(366),top),new(X(379),top+Y(13)),
                    new(X(379),end),new(X(33),end),new(X(21),end-Y(12)),new(X(21),top+Y(8))];
                Cv2.FillConvexPoly(mat,panel,navy,LineTypes.AntiAlias);
                Cv2.Polylines(mat,new[]{panel},true,new Scalar(113,86,42,165),1,LineTypes.AntiAlias);
                Cv2.Line(mat,panel[0],new(X(106),top),accent,Stroke(2),LineTypes.AntiAlias);
                Cv2.Line(mat,Scale(new(34,276)),Scale(new(365,276)),new Scalar(96,70,37,190),1);
                for(int k=0;k<3;k++)
                    Cv2.Line(mat,Scale(new(262+7*k,266)),Scale(new(268+7*k,253)),
                        k==2 || pace=="sprint" || pace=="run" && k==1 ? accent : new Scalar(105,80,47,195),Stroke(3));
                SetBkMode(dc,1);
                void Label(string value,int y,int size,int weight,uint color,int left=36,int right=373)
                {
                    if (!_fonts.TryGetValue((Y(size),weight),out var font))
                        _fonts[(Y(size),weight)] = font = CreateFontW(-Y(size),0,0,0,weight,0,0,0,1,0,0,4,0,"Microsoft YaHei UI");
                    var prev = SelectObject(dc,font);
                    try
                    {
                        SetTextColor(dc,color);
                        var bounds = new NativeRect { Left=X(left), Top=Y(y), Right=X(right), Bottom=Y(y+30) };
                        DrawTextW(dc,value,-1,ref bounds,0x8824);
                    }
                    finally { SelectObject(dc,prev); }
                }
                Label(frame.Title,245,21,700,0xfff7eb,36,258);
                Label(pace switch { "stale"=>"上次定位","estimate"=>"沿线推算","sprint"=>"冲刺","precise"=>"精准靠近","run"=>"跑步",_=>"定位" },
                    246,18,700,(uint)(accent.Val0*65536+accent.Val1*256+accent.Val2),289,375);
                for (int i=0;i<frame.Rows.Length;i++)
                    Label(frame.Rows[i],278+28*i,19,500,i==frame.Rows.Length-1 ? 0xfff9ecu : 0xcbb39bu);
                GdiFlush();
                for (int y=top;y<end;y++)
                for (int x=X(34);x<X(373);x++)
                {
                    byte* p = (byte*)pixels + (y*w+x)*4;
                    p[3] = Math.Max(p[3],Math.Max(p[0],Math.Max(p[1],p[2])));
                }
                NativePoint size = new() { X=w, Y=h }, zero=default;
                int blend = 0x01ff0000;
                return UpdateLayeredWindow(hwnd,0,ref origin,ref size,dc,ref zero,0,ref blend,2);
            }
        }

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
