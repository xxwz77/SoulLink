using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using SoulLink.Services;
using static Program;

// Exercise only the test host and its own child, without a desktop capture,
// remote connection, credentials, control messages to SoulLink, or user input.
internal static class WindowCheck
{
    private const int Width = 640, Height = 360;
    internal static void Run()
    {
        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        Exception? failure = null;
        app.Startup += async (_, _) =>
        {
            try
            {
                using var host = new HwndSource(new HwndSourceParameters("CPU-present-test", Width, Height)
                {
                    WindowStyle = unchecked((int)0x82000000), ExtendedWindowStyle = 0x08000080,
                    PositionX = -32000, PositionY = -32000
                });
                ShowWindow(host.Handle, 4); // non-activating, off screen
                var start = new ProcessStartInfo(Environment.ProcessPath!)
                {
                    UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                if (System.IO.Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(typeof(WindowCheck).Assembly.Location);
                start.ArgumentList.Add("--child");
                using var worker = Process.Start(start)!;
                using var input = worker.StandardInput;
                var token = timeout.Token;
                await input.WriteLineAsync($"{Environment.ProcessId} {host.Handle}");
                string? line = await worker.StandardOutput.ReadLineAsync(token);
                Require(long.TryParse(line, out long hwnd) &&
                    NativeRdpWorkerGpuWindow.OwnedChild(hwnd, host.Handle, worker.Id) &&
                    !NativeRdpWorkerGpuWindow.OwnedChild(hwnd, host.Handle, Environment.ProcessId), "Child ownership");
                await input.WriteLineAsync("paint");
                Console.WriteLine(await worker.StandardOutput.ReadLineAsync(token) ?? throw new InvalidOperationException("Child did not paint"));
                ShowWindow(host.Handle, 0);
                await input.WriteLineAsync("hidden");
                Require(await worker.StandardOutput.ReadLineAsync(token) == "paused", "Hidden parent");
                Require(SetWindowPos(host.Handle, 0, 0, 0, Width / 2, Height / 2, 0x16), "Host resize");
                ShowWindow(host.Handle, 4);
                await input.WriteLineAsync("resume");
                Console.WriteLine(await worker.StandardOutput.ReadLineAsync(token) ?? throw new InvalidOperationException("Child did not resume"));
                await worker.WaitForExitAsync(token);
                Require(worker.ExitCode == 0 && !NativeRdpWorkerGpuWindow.OwnedChild(hwnd, host.Handle, worker.Id),
                    "Child retirement");
                Console.WriteLine("PASS worker HWND ownership, hide, resize, resume and retirement");
            }
            catch (Exception error) { failure = error; }
            finally { app.Shutdown(); }
        };
        app.Run();
        if (failure != null) throw failure;
    }

    internal static int Child()
    {
        var parts = Console.ReadLine()?.Split(' ') ?? [];
        Require(parts.Length == 2, "Missing test host");
        int owner = int.Parse(parts[0]);
        Require(GetNamedPipeServerProcessId(GetStdHandle(-10), out uint parent) && parent == owner,
            "Test host must own the input pipe");
        long host = long.Parse(parts[1]);
        using var window = new NativeRdpWorkerGpuWindow(host, owner);
        Console.WriteLine(window.Handle);
        Require(Console.ReadLine() == "paint" && window.Resize() && window.IsShown, "Worker attachment");
        var surface = new CpuSurface(new(Width, Height), 1);
        surface.Destination.Fill(255);
        using var memory = new Dib(Width, Height);
        Require(surface.Submit(1, 1, false, 0, memory.DC), "First complete frame");
        var initial = Paint();
        Require(Console.ReadLine() == "hidden" && !window.IsShown, "Worker still visible");
        Console.WriteLine("paused");
        Require(Console.ReadLine() == "resume" && window.Resize() && window.IsShown, "Worker restore");
        var restored = Paint();
        Require(restored.Right < initial.Right && restored.Bottom < initial.Bottom, "Resize did not shrink the viewport");
        return 0;

        Bounds Paint()
        {
            // Use the actual parent client rectangle, including its DPI, rather
            // than assuming HwndSource kept the requested startup dimensions.
            Require(GetClientRect((nint)host, out var parentBounds), "Missing parent bounds");
            int width = parentBounds.Right, height = parentBounds.Bottom;
            Require(GetClientRect(window.Handle, out var bounds) && bounds.Right == width && bounds.Bottom == height,
                $"Unexpected child bounds {bounds.Right}x{bounds.Bottom}, parent {width}x{height}");
            nint dc = GetDC(window.Handle);
            Require(dc != 0, "Worker DC");
            try
            {
                int clip = Dib.GetClipBox(dc, out _);
                bool accepted = surface.Repaint(dc, width, height);
                Require(clip > 0 && accepted == (clip > 1), "Unexpected clip or paint result");
                Console.WriteLine($"HWND {width}x{height} clip={clip} submitted={accepted}");
            }
            finally { ReleaseDC(window.Handle, dc); }
            return bounds;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bounds { public int Left, Top, Right, Bottom; }
    [DllImport("kernel32")] private static extern nint GetStdHandle(int handle);
    [DllImport("kernel32")] private static extern bool GetNamedPipeServerProcessId(nint pipe, out uint pid);
    [DllImport("user32")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32")] private static extern bool GetClientRect(nint hwnd, out Bounds rect);
    [DllImport("user32")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32")] private static extern int ReleaseDC(nint hwnd, nint dc);
}
