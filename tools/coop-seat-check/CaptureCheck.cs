#if CAPTURE_TEST
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using OpenCvSharp;
using SoulLink.CoopSeat;

namespace SoulLink.Plugins.GameAutomation;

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
                for (var i = 0; i < 2; i++)
                {
                    window.Background = i == 0 ? Brushes.RoyalBlue : Brushes.OrangeRed;
                    await Task.Delay(200);
                    var color = await Task.Run(() =>
                    {
                        using var source = new WindowCapture(hwnd);
                        using var image = source.Capture((w,h) => new OpenCvSharp.Rect(0,0,w,h), CancellationToken.None);
                        if (image.Cols != 1920 || image.Rows != 1080) throw new InvalidOperationException();
                        return image.At<Vec3b>(540,960);
                    });
                    if (i == 0 ? color.Item0 < color.Item2 + 80 : color.Item2 < color.Item0 + 80)
                        throw new InvalidOperationException("Captured color mismatch");
                }
                Console.WriteLine("WGC synthetic HWND, color, normalized resolution, dispose and reopen passed");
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
