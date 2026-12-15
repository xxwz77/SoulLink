#if CAPTURE_TEST
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using OpenCvSharp;


namespace SoulLink.CoopSeat;

internal static class GameWindow
{
    public const int Width = 1920, Height = 1080;
}

// Only capture the synthetic HWND created by this test. No game lookup or input.
internal static class CaptureCheck
{
    [STAThread]
    public static int Main()
    {
        var app = new Application();
        var window = new System.Windows.Window
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            Width = 320, Height = 180, Background = Brushes.RoyalBlue, Title = "SoulLink WGC test"
        };
        var result = 1;
        window.Show();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var deadline = timeout.Token.Register(() => app.Dispatcher.InvokeAsync(() => app.Shutdown(1)));
        app.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                foreach (bool software in new[] { false, true })
                for (var i = 0; i < 2; i++)
                {
                    window.Width = i == 0 ? 320 : 640;
                    window.Height = i == 0 ? 180 : 360;
                    window.Background = i == 0 ? Brushes.RoyalBlue : Brushes.OrangeRed;
                    await Task.Delay(200);
                    var color = await Task.Run(() =>
                    {
                        using var source = new WindowCapture(hwnd, software);
                        using var image = source.Capture((w,h) => new OpenCvSharp.Rect(0,0,w,h), timeout.Token, fresh: i == 1);
                        if (image.Cols != 1920 || image.Rows != 1080) throw new InvalidOperationException();
                        return image.At<Vec3b>(540,960);
                    });
                    if (i == 0 ? color.Item0 < color.Item2 + 80 : color.Item2 < color.Item0 + 80)
                        throw new InvalidOperationException("Captured color mismatch");
                }
                Console.WriteLine("WGC default and WARP synthetic HWND, color, normalized resolution, dispose and reopen passed");
                result = 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { app.Shutdown(); }
        });
        app.Run();
        return result;
    }
}
#endif
