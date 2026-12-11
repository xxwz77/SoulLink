using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SoulLink.Models;
using SoulLink.Services;

internal static class NativeRdpViewportCheck
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--mask-capture"])
        {
            CheckBackgroundMaskCapture();
            return;
        }
        if (args is ["--mask-cover", var capture])
        {
            CheckGpuPauseCover(capture);
            return;
        }
        if (args is ["--gpu-health"])
        {
            CheckGpuHealth();
            return;
        }
        int unexpectedStops = 0;
        var first = new NativeGpuTabViewport(new(1920, 1080), "first", () => unexpectedStops++, false, false);
        var second = new NativeGpuTabViewport(new(1920, 1080), "second", () => unexpectedStops++, false, false);
        var canvas = new Canvas { ClipToBounds = true };
        canvas.Children.Add(first);
        canvas.Children.Add(second);
        var source = new WriteableBitmap(960, 540, 96, 96, PixelFormats.Bgr32, null);
        var cpu = new NativeRdpFrameViewport(new Image { Source = source }) { ClipToBounds = true };
        Canvas.SetLeft(cpu, 0);
        Canvas.SetTop(cpu, 0);
        canvas.Children.Add(cpu);
        cpu.Visibility = Visibility.Collapsed;
        var outer = new ScrollViewer
        {
            Content = canvas,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var window = new Window { Width = 980, Height = 610, Left = -2400, Top = -1200, Content = outer,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false };

        void Render()
        {
            window.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(() => { }));
            first.RefreshWindowClip();
            second.RefreshWindowClip();
        }

        void Layout(ConsoleLayoutMode mode, params NativeGpuTabViewport[] shown)
        {
            int width = (int)outer.ActualWidth, height = (int)outer.ActualHeight;
            var result = ViewLayout.Compute(width, height, mode, shown.Length);
            if (result.NeedsScroll)
            {
                width -= (int)SystemParameters.VerticalScrollBarWidth;
                result = ViewLayout.Compute(width, height, mode, shown.Length);
            }
            outer.VerticalScrollBarVisibility = result.NeedsScroll ? ScrollBarVisibility.Visible : ScrollBarVisibility.Disabled;
            if (mode == ConsoleLayoutMode.Single) outer.ScrollToTop();
            first.Visibility = second.Visibility = Visibility.Collapsed;
            canvas.Width = width;
            canvas.Height = Math.Max(height, result.ContentHeight);
            for (int i = 0; i < shown.Length; i++)
            {
                var rect = result.Tiles[i];
                shown[i].Width = rect.Width;
                shown[i].Height = rect.Height;
                Canvas.SetLeft(shown[i], rect.X);
                Canvas.SetTop(shown[i], rect.Y);
                shown[i].Visibility = Visibility.Visible;
            }
            Render();
        }

        try
        {
            window.Show();
            Render();
            first.ApplyFit(new(NativeRdpFit.Stretch, false));
            second.ApplyFit(new(NativeRdpFit.Stretch, false));
            Layout(ConsoleLayoutMode.TwoColumn, first, second);
            Require(first.WindowReady.IsCompletedSuccessfully && second.WindowReady.IsCompletedSuccessfully, "both child HWNDs exist");
            nint firstWindow = first.WindowReady.Result, secondWindow = second.WindowReady.Result;
            var right = CheckGpu(second, secondWindow, window, "right column");

            Layout(ConsoleLayoutMode.Single, second);
            var single = CheckGpu(second, secondWindow, window, "right column moved to single origin");
            Require(single.Width > right.Width && single.X < right.X, "same GPU HWND moved and resized");
            Require(ReadClip(firstWindow).IsEmpty, "former left column has no visible pixels");

            foreach (int fit in new[] { NativeRdpFit.Complete, NativeRdpFit.Stretch, NativeRdpFit.Original, NativeRdpFit.Cover })
            {
                second.ApplyFit(new(fit, false));
                Render();
                CheckGpu(second, secondWindow, window, $"fit mode {fit}");
                if (fit == NativeRdpFit.Original)
                {
                    var scroll = (ScrollViewer)second.Child;
                    Require(scroll.ScrollableWidth > 0 && scroll.ScrollableHeight > 0, "1:1 view has both scroll ranges");
                    scroll.ScrollToHorizontalOffset(174);
                    scroll.ScrollToVerticalOffset(93);
                    Render();
                    CheckGpu(second, secondWindow, window, "inner x/y scroll");
                }
            }

            Layout(ConsoleLayoutMode.Grid, first, second);
            CheckGpu(first, firstWindow, window, "grid restores former hidden HWND");
            CheckGpu(second, secondWindow, window, "grid recomputes GPU crop");
            Layout(ConsoleLayoutMode.OneColumn, first, second);
            outer.ScrollToBottom();
            Render();
            CheckGpu(second, secondWindow, window, "outer scroll repositions GPU HWND");
            Layout(ConsoleLayoutMode.Single, second);
            Require(outer.VerticalOffset == 0, "single resets outer scroll origin");
            CheckGpu(second, secondWindow, window, "single after outer scroll");

            second.Visibility = Visibility.Collapsed;
            cpu.Width = canvas.Width;
            cpu.Height = canvas.Height;
            cpu.Visibility = Visibility.Visible;
            foreach (int fit in new[] { NativeRdpFit.Complete, NativeRdpFit.Stretch, NativeRdpFit.Original, NativeRdpFit.Cover })
            {
                cpu.Apply(new(fit, false), 960, 540);
                Render();
                var visible = cpu.VisibleContentBounds(window);
                Require(!visible.IsEmpty && visible.Width <= cpu.Width + 1 && visible.Height <= cpu.Height + 1,
                    $"CPU fit {fit} stays inside its tile");
            }
            Require(unexpectedStops == 0, "reflow does not stop either GPU host");
            Console.WriteLine("PASS: GPU HWND position and clip after column/single/grid switches, four fit modes and nested scroll; CPU fit bounds");
        }
        finally
        {
            first.ReleaseDeviceWindow();
            second.ReleaseDeviceWindow();
            window.Close();
        }
        NativeRdpPointerCheck.Run();
    }

    private static void CheckGpuHealth()
    {
        var budget = new NativeGpuFirstPictureBudget();
        Require(!budget.Exceeded(1000, 2, namedLogin: false) && !budget.Exceeded(20000, 2, namedLogin: true),
            "first-frame budget waits for a named login");
        Require(!budget.Exceeded(31000, 2, namedLogin: true) && !budget.Exceeded(40000, 0, namedLogin: true),
            "hidden polling cannot cause visible first-frame timeout");
        Require(!budget.Exceeded(50000, 3, namedLogin: true) && !budget.Exceeded(61999, 3, namedLogin: true) &&
            budget.Exceeded(62000, 3, namedLogin: true), "new drawable target earns its own exact 12-second first-frame budget");

        Require(NativeGpuPicturePolicy.ReadFailure(1, 2, 2, 5, 0) == NativeGpuFailureEvidence.CodecParameters &&
            NativeGpuPicturePolicy.ReadFailure(1, 2, 2, 7, 0) == NativeGpuFailureEvidence.DecodeOrCompose &&
            NativeGpuPicturePolicy.ReadFailure(1, 2, 2, 9, 0x887A0005) == NativeGpuFailureEvidence.DeviceRemoved,
            "pinned codec and device failure evidence are recognized");
        Require(NativeGpuPicturePolicy.ReadFailure(1, 2, 2, 0, 0x80004005) == NativeGpuFailureEvidence.FailedHresult &&
            NativeGpuPicturePolicy.ReadFailure(1, 2, 2, 0, 0x087A0001) == NativeGpuFailureEvidence.None,
            "a failing HRESULT is distinct from a successful occlusion status");
        Require(NativeGpuPicturePolicy.ReadFailure(1, 2, 2, 12, 0) == NativeGpuFailureEvidence.None &&
            NativeGpuPicturePolicy.ReadFailure(1, 2, 2, 13, 0) == NativeGpuFailureEvidence.None &&
            NativeGpuPicturePolicy.ReadFailure(1, 1, 2, 7, 0x80004005) == NativeGpuFailureEvidence.None,
            "transport/channel end, missing present, and mismatched ABI context do not report a decoder failure");
        Require(NativeGpuPicturePolicy.Codec(0x0B) == "avc420" && NativeGpuPicturePolicy.Codec(0x0E) == "avc444" &&
            NativeGpuPicturePolicy.Codec(0x0F) == "avc444v2" && NativeGpuPicturePolicy.Codec(0) == "unconfirmed", "reported codec comes from wire evidence");
        Console.WriteLine("PASS: named visible first-frame budget, scoped native fault evidence, transport end and occlusion distinction");
    }

    private static void CheckBackgroundMaskCapture()
    {
        var request = new NativeRemoteMaskFrameWindow();
        request.Begin(1000, visible: false);
        Require(request.ConcealUnconfirmed && request.Deadline > 1000 && !request.ReadyForBackgroundPause, "hidden preparation retains no old picture");
        request.ObserveFrame(4000, presented: false);
        Require(request.State == NativeRemoteMaskFrameState.Waiting && request.Deadline == 0 && !request.ReadyForBackgroundPause,
            "preparation cannot keep sampling or authorize wire pause without a helper acknowledgement");
        request.ChangeMarker(6000, hasMarker: true);
        Require(request.CanRequestRepaint(6010, 0), "hidden valid helper marker may request repaint");
        Require(!request.ConfirmsGpuFrame(6600, 6200, 6100), "gpu evidence must follow the current repaint");
        Require(request.ConfirmsGpuFrame(6600, 6200, 6500), "gpu evidence uses a newly committed frame from the finite capture window");
        request.ObserveFrame(14000, presented: false);
        Require(request.State == NativeRemoteMaskFrameState.TimedOut && request.ReadyForBackgroundPause && request.ConcealUnconfirmed,
            "no gpu commit leaves frame unconfirmed but a real helper marker allows background pause");
        Require(request.ObserveVisibility(15000, visible: true) && request.ConcealUnconfirmed && !request.ReadyForBackgroundPause &&
            request.CanRequestRepaint(15001, 6200) && !request.ConfirmsGpuFrame(15400, 6200, 6500),
            "foreground enters one fresh window, rejects the old repaint, and keeps the old surface concealed");
        request.ObserveFrame(15400, presented: true);
        Require(request.State == NativeRemoteMaskFrameState.Presented && !request.ConcealUnconfirmed && request.Deadline == 0,
            "verified foreground picture ends the capture and clears concealment");
        request.Reset();
        Require(request.State == NativeRemoteMaskFrameState.Off && !request.ReadyForBackgroundPause, "removal retires the exact window");

        var cadence = new NativeRemoteMaskFrameCadence();
        cadence.Set(8000);
        Require(cadence.TrySample(1000) && !cadence.TrySample(1001) && !cadence.TrySample(1249) && cadence.TrySample(1250)
            && !cadence.TrySample(8000), "background copies are rate-limited and end at the deadline");

        var sink = new object();
        NativeTabCanvasPlan canvas = default;
        using var presentation = new NativeTabPresentation(sink, plan => canvas = plan, () => 1, () => 1, () => false);
        NativeTabPresentation.SetViewportVisible(sink, visible: true);
        Require(presentation.PlanPoll().Visible, "ordinary foreground frame requested");
        long deadline = Environment.TickCount64 + 8000;
        NativeTabPresentation.SetRemoteMaskFrameCapture(sink, deadline, concealUnconfirmed: true);
        int commits = 0;
        presentation.Accept(new(new(), true), _ => ++commits > 0);
        Require(commits == 0, "prior ordinary poll is not captured in the new mask request");
        NativeTabPresentation.SetRemoteMaskFrameCapture(sink, 0, concealUnconfirmed: false);
        NativeTabPresentation.TrySet(sink, DevGraphicsMode.Auto);
        NativeTabPresentation.SetAutoProtection(sink, keepPicture: false);
        NativeTabPresentation.SetViewportVisible(sink, visible: false);
        Require(!presentation.PlanPoll().Visible && canvas.Freeze, "normal hidden auto holds the committed picture");
        NativeTabPresentation.SetRemoteMaskFrameCapture(sink, deadline, concealUnconfirmed: true);
        Require(canvas is { Draw: false, CaptureMask: true, ConcealUnconfirmedMask: true, Manual: false } &&
            presentation.PlanPoll().Visible, "hidden CPU takes a bounded sample without showing or taking input");
        presentation.Accept(new(new(), true), _ => ++commits > 0);
        Require(commits == 1 && !presentation.PlanPoll().Visible, "CPU publishes captured pixels and skips the next background copy");
        NativeTabPresentation.SetRemoteMaskFrameCapture(sink, deadline + 100, concealUnconfirmed: true);
        Require(presentation.PlanPoll().Visible, "new window starts a new bounded copy");
        NativeTabPresentation.SetRemoteMaskFrameCapture(sink, 0, concealUnconfirmed: true);
        presentation.Accept(new(new(), true), _ => ++commits > 0);
        Require(commits == 1 && !presentation.PlanPoll().Visible && !canvas.Draw && !canvas.Manual, "retired CPU copy cannot display after timeout");

        var gpu = new NativeGpuTabViewport(new(120, 30), "offline", () => { }, false, false);
        try
        {
            gpu.SetRemoteMaskFrameCapture(deadline);
            long now = Environment.TickCount64;
            Require(gpu.PresentationStamp <= 0 && gpu.CanSampleRemoteMask(now) && !gpu.CanSampleRemoteMask(now + 1),
                "gpu may attempt one sample without a visible target");
            gpu.ObserveRemoteMaskFrame(deadline - 1);
            Require(gpu.LastRemoteMaskFrameAt(deadline) == 0, "gpu discards stale capture epoch");
            gpu.ObserveRemoteMaskFrame(deadline);
            Require(gpu.LastRemoteMaskFrameAt(deadline) == 0, "gpu commits without a drawable target cannot establish visible evidence");
            gpu.SetRemoteMaskFrameCapture(0);
            Require(gpu.LastRemoteMaskFrameAt(deadline) == 0 && !gpu.CanSampleRemoteMask(now + 250),
                "gpu drops evidence and stops sampling on retiring the window");
        }
        finally { gpu.ReleaseDeviceWindow(); }

        var marker = new RdpRemoteMaskSession.Marker(12, 6, 0x35);
        var pixels = new byte[120 * 30 * 4];
        for (int cell = 0; cell < 10; cell++)
        {
            byte color = (byte)(cell == 1 || cell >= 2 && (marker.Nonce & 1 << (cell - 2)) != 0 ? 100 : 40);
            for (int x = marker.X + cell * 8; x < marker.X + (cell + 1) * 8; x++)
                for (int channel = 0; channel < 3; channel++) pixels[(10 * 120 + x) * 4 + channel] = color;
        }
        var frames = new NativeRemoteMaskFrame();
        frames.SetCapture(true);
        frames.ObserveCommitted(120, 30, 480, pixels);
        frames.SetMarker(marker);
        Require(frames.Presented, "verified CPU marker may be recognized from an earlier committed frame");
        frames.SetCapture(false);
        frames.SetCapture(true);
        frames.SetMarker(marker);
        Require(!frames.Presented, "new CPU capture cannot reuse an earlier request's pixels");

        var remoteMount = new object();
        using var paused = new NativeTabPresentation(remoteMount, _ => { }, () => 1, () => 1, () => false);
        paused.Accept(new(null, false, Output: new(DevNativeOutputCapability.Suppress, DevNativeOutputState.SuppressWritten, true, 2)), _ => false);
        NativeTabPresentation.SetViewportVisible(remoteMount, true);
        Require(NativeTabPresentation.TryRead(remoteMount) is { RemotePauseSupported: false },
            "first bitmap does not authorize operations on the Windows session");
        paused.SetVerifiedRemoteOwner(true);
        NativeTabPresentation.TrySet(remoteMount, DevGraphicsMode.RemotePause);
        var manualIntent = paused.PlanPoll().RemoteModeStillCurrent;
        NativeTabPresentation.SetViewportVisible(remoteMount, false);
        Require(manualIntent?.Invoke() == true && paused.PlanPoll() is { Visible: false, RequestsRemotePause: true },
            "page exit or minimize does not cancel an established manual pause or request a copy");
        NativeTabPresentation.SetViewportVisible(remoteMount, true);
        Require(manualIntent?.Invoke() == true && paused.PlanPoll() is { Visible: false, RequestsRemotePause: true },
            "return to the paused CPU view retains its old front without a fresh frame or resume");
        NativeTabPresentation.TrySet(remoteMount, DevGraphicsMode.Auto);
        NativeTabPresentation.SetAutoProtection(remoteMount, keepPicture: false, requestRemotePause: true);
        var autoIntent = paused.PlanPoll().RemoteModeStillCurrent;
        NativeTabPresentation.SetViewportVisible(remoteMount, false);
        NativeTabPresentation.SetViewportVisible(remoteMount, true);
        Require(autoIntent?.Invoke() == true && paused.PlanPoll() is { Visible: false, RequestsRemotePause: true },
            "confirmed automatic CPU pause stays on the same remote intent across local visibility switches");
        NativeTabPresentation.SetCaptureInUse(remoteMount, true);
        NativeTabPresentation.SetViewportVisible(remoteMount, false);
        Require(autoIntent?.Invoke() == false && paused.PlanPoll() is { Visible: false, RequestsRemotePause: false },
            "live capture resumes remote output without copying a local hidden frame");
        NativeTabPresentation.SetCaptureInUse(remoteMount, false);
        Require(paused.PlanPoll() is { Visible: false, RequestsRemotePause: true },
            "ending capture restores the selected automatic remote pause");
        var verifiedIntent = paused.PlanPoll().RemoteModeStillCurrent;
        paused.SetVerifiedRemoteOwner(false);
        Require(verifiedIntent?.Invoke() == false && paused.PlanPoll() is { RequestsRemotePause: false },
            "losing the connection-bound Windows session revokes the queued remote operation");

        var pendingMount = new object();
        NativeTabCanvasPlan pendingCanvas = default;
        using var pending = new NativeTabPresentation(pendingMount, plan => pendingCanvas = plan, () => 1, () => 1, () => true);
        NativeTabPresentation.SetViewportVisible(pendingMount, true);
        Require(pending.PlanPoll().Visible, "foreground starts an in-flight copy");
        NativeTabPresentation.SetViewportVisible(pendingMount, false);
        NativeTabPresentation.TrySet(pendingMount, DevGraphicsMode.Auto);
        NativeTabPresentation.SetAutoProtection(pendingMount, keepPicture: false);
        Require(!pendingCanvas.Freeze, "hiding waits for the copy already in flight");
        pending.Accept(new(null, false), _ => false);
        NativeTabPresentation.SetViewportVisible(pendingMount, false);
        Require(pendingCanvas is { Draw: false, Freeze: true }, "a hidden queued paint cannot prevent the auto pause from settling");
        NativeTabPresentation.SetViewportVisible(pendingMount, true);
        Require(!pending.PlanPoll().Visible, "revealing the viewport preserves settled automatic pause");
        Console.WriteLine("PASS: bounded background RDP mask capture, CPU commit/marker, GPU evidence, timeout and foreground recovery");
    }

    private static void CheckGpuPauseCover(string capture)
    {
        var wallpaper = Brushes.Magenta;
        var root = new Grid { Background = wallpaper };
        root.ColumnDefinitions.Add(new());
        root.ColumnDefinitions.Add(new());
        var viewport = new NativeGpuTabViewport(new(320, 180), "isolated", () => { }, false, false);
        Grid.SetColumn(viewport, 1);
        root.Children.Add(viewport);
        var window = new Window
        {
            Width = 640, Height = 180, Left = -2300, Top = -1100, Content = root,
            ResizeMode = ResizeMode.NoResize, WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false,
        };
        void Render()
        {
            window.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ContextIdle, () => { });
            viewport.RefreshWindowClip();
        }
        try
        {
            window.Show();
            viewport.ApplyFit(new(NativeRdpFit.Stretch, false));
            Render();
            nint hwnd = viewport.WindowReady.Result;
            Require(!ReadClip(hwnd).IsEmpty, "isolated right GPU child initially drawable");
            long initialStamp = viewport.PresentationStamp;
            Require(initialStamp > 0 && viewport.ReadPictureHealth() is { PolledStamp: 0, PresentedStamp: 0, NamedLoginObserved: false },
                "a drawable HWND is not itself a polled or presented frame");
            viewport.ObservePicturePoll(initialStamp, namedLogin: true);
            Require(viewport.ReadPictureHealth().PolledStamp == initialStamp && viewport.ReadPictureHealth().PresentedStamp == 0,
                "named login and poll are distinct from first presentation");
            Require(viewport.ObservePresentedPoll(initialStamp, 11, 2) && viewport.ReadPictureHealth() is { DecodedEpoch: 2, PresentedSequence: 11, Faulted: false } health &&
                health.PresentedStamp == initialStamp, "current drawable stamp can record validated presentation");
            viewport.ObservePresentedPoll(initialStamp, 12, 2);
            Require(viewport.ReadPictureHealth() is { DecodedEpoch: 2, PresentedSequence: 12 },
                "the same decoder generation reports a later validated presentation");
            long maskDeadline = Environment.TickCount64 + 5000;
            viewport.SetRemoteMaskFrameCapture(maskDeadline);
            Require(!ReadClip(hwnd).IsEmpty && viewport.LastRemoteMaskFrameAt(maskDeadline) == 0,
                "mask capture keeps the GPU child drawable and does not synthesize evidence");
            viewport.ObserveRemoteMaskFrame(maskDeadline);
            Require(viewport.LastRemoteMaskFrameAt(maskDeadline) > 0,
                "exact live capture window accepts a validated GPU commit");
            viewport.SetLocalPresentationAvailable(false);
            viewport.Visibility = Visibility.Collapsed;
            Render();
            Require(ReadClip(hwnd).IsEmpty, "inactive page clips the GPU child");
            viewport.Visibility = Visibility.Visible;
            viewport.SetLocalPresentationAvailable(true);
            Render();
            viewport.SetRemoteMaskFrameCapture(0);
            Require(!ReadClip(hwnd).IsEmpty && viewport.LastRemoteMaskFrameAt(maskDeadline) == 0,
                "retiring the mask capture restores the same GPU child and clears stale evidence");
            long restoredStamp = viewport.PresentationStamp;
            Require(restoredStamp > initialStamp && !viewport.ObservePresentedPoll(initialStamp, 13, 2) &&
                viewport.ReadPictureHealth().PresentedStamp != restoredStamp, "a retained frame cannot prove the new drawable stamp");
            viewport.ObservePicturePoll(restoredStamp, namedLogin: true);
            Require(viewport.ObservePresentedPoll(restoredStamp, 13, 3) &&
                viewport.ReadPictureHealth() is { PresentedSequence: 13, DecodedEpoch: 3 } restored &&
                restored.PolledStamp == restoredStamp && restored.PresentedStamp == restoredStamp,
                "restored stamp records only the new exact viewport's same-stream presentation");
            Console.WriteLine("PASS: exact GPU child stays drawable for mask capture, then clears evidence on retirement");
        }
        finally
        {
            viewport.ReleaseDeviceWindow();
            window.Close();
        }
    }

    private static Int32Rect CheckGpu(NativeGpuTabViewport viewport, nint hwnd, Window window, string label)
    {
        var content = viewport.VisibleContentBounds(window);
        var from = window.PointToScreen(content.TopLeft);
        var to = window.PointToScreen(content.BottomRight);
        var actual = ReadClip(hwnd);
        Require(!actual.IsEmpty && Math.Abs(actual.X - from.X) <= 2 && Math.Abs(actual.Y - from.Y) <= 2 &&
            Math.Abs(actual.X + actual.Width - to.X) <= 2 && Math.Abs(actual.Y + actual.Height - to.Y) <= 2,
            $"{label}: native {actual} expected {from} to {to}");
        return actual;
    }

    private static Int32Rect ReadClip(nint hwnd)
    {
        if (!IsWindowVisible(hwnd) || !GetWindowRect(hwnd, out var physical)) return Int32Rect.Empty;
        nint region = CreateRectRgn(0, 0, 0, 0);
        try
        {
            int kind = GetWindowRgn(hwnd, region);
            if (kind == 1) return Int32Rect.Empty;
            if (kind > 1 && GetRgnBox(region, out var clip) > 1)
                return new(physical.Left + clip.Left, physical.Top + clip.Top, clip.Right - clip.Left, clip.Bottom - clip.Top);
            return new(physical.Left, physical.Top, physical.Right - physical.Left, physical.Bottom - physical.Top);
        }
        finally { DeleteObject(region); }
    }

    private static void Require(bool value, string label)
    {
        if (!value) throw new InvalidOperationException(label);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { internal int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out NativeRect bounds);
    [DllImport("user32.dll")] private static extern int GetWindowRgn(nint window, nint region);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern int GetRgnBox(nint region, out NativeRect bounds);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint value);
}

namespace SoulLink.Services
{
    internal readonly record struct DevRdpRasterSize(int Width, int Height);
    [Flags] internal enum DevNativeOutputCapability { Suppress = 1 }
    internal enum DevNativeOutputState { ResumeWritten, SuppressWritten, WriteFailed }
    internal readonly record struct DevNativeOutputStatus(DevNativeOutputCapability Capabilities, DevNativeOutputState State,
        bool MayBeSuppressing, ulong BitmapUpdates);
    internal enum DevGraphicsMode { Normal, Reduced, Hidden, RemotePause, Auto }
    internal enum DevActualGraphicsMode { Hidden, AwaitingRemoteResume, Reduced, Normal, RemotePaused }
    internal readonly record struct RdpAutoBgiStatus;
    internal static class DevGraphicsModePolicy { internal static TimeSpan ReducedInterval => TimeSpan.FromMilliseconds(250); }
    internal readonly record struct EndurancePresentation(bool Visible, long LastPainted, bool Coalescing, bool RequestsRemotePause,
        Func<bool>? RemoteModeStillCurrent);
    internal sealed class EnduranceFrame;
    internal sealed record EndurancePoll(EnduranceFrame? Frame, bool NamedLogin, long AcceptedPdus = 0, DevNativeOutputStatus? Output = null);
    internal static class ExperimentalModule { internal static bool Enabled => true; }
    internal static class RdpRemoteMaskSession { internal sealed record Marker(int X, int Y, byte Nonce); }
    internal static class RdpPauseMaskArtwork { internal static byte[]? Read(Guid revision) => null; }
    internal static class NativeTabLogoffCommand { internal sealed class Owner; }
    internal sealed class NativeTabInputTiming { internal void RecordInput(TimeSpan queued, TimeSpan send, bool accepted) { } }
    internal sealed class NativeTabVisualInputTiming { internal void Arm(long queued, long send, long completed) { } }
    internal sealed class NativeManualCaptureView : IDisposable
    {
        internal NativeManualCaptureView(Border input, NativeManualInputController controller, Func<NativeManualScope?> scope) { }
        internal void Relock() { }
        internal NativeManualScope? WorkerScope() => null;
        internal void StopFromOwner() { }
        public void Dispose() { }
    }
}
