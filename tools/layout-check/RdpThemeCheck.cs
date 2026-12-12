using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SoulLink;
using SoulLink.Services;
using SoulLink.Views;

internal static class RdpThemeCheck
{
    [STAThread]
    private static void Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/SoulLink;component/Theme/Styles.xaml")
        });
        // The QA constructor skips account loading, hooks and background services.
        var page = new ConsolePage(null, qa: true);
        page.ViewPage.Visibility = page.NativeRdpTabHost.Visibility = Visibility.Visible;
        var gpu = MakeBar("GPU 画面 · Intel(R) UHD Graphics · AVC444");
        var cpu = MakeBar("CPU · 兼容位图");
        page.NativeRdpTabHost.Children.Add(gpu);
        page.NativeRdpTabHost.Children.Add(cpu);
        Canvas.SetLeft(cpu, 510);

        // The reduced QA shell detaches the settings page. Keep the real idle
        // controls in the window so they also receive resource invalidations.
        ((Panel)page.IdleScreen.Parent).Children.Remove(page.IdleScreen);
        var window = new Window
        {
            Content = new Grid { Children = { page, page.IdleScreen } },
            ShowActivated = false, ShowInTaskbar = false, Opacity = 0, Width = 1100, Height = 650
        };
        try
        {
            window.Show();
            foreach (bool tiled in new[] { false, true })
            {
                cpu.Visibility = tiled ? Visibility.Visible : Visibility.Collapsed;
                gpu.Width = tiled ? 500 : 1010;
                foreach (int mode in new[] { 1, 2, 1 })
                {
                    App.Config.Settings.ThemeMode = mode;
                    ThemeManager.Apply();
                    window.UpdateLayout();
                    Check(page.ViewPage.Background, "DesktopPanel");
                    Check(page.IdleScreen.Background, "WindowBackground");
                    Check(page.IdleTitle.Foreground, "TextPrimary");
                    Check(page.IdleCaption.Foreground, "TextSecondary");
                    Check(page.IdleHint.Foreground, "TextSecondary");
                    Check(page.IdleOpen.Foreground, "TextPrimary");
                    VerifyBar(gpu, "Intel UHD · AVC444");
                    if (tiled) VerifyBar(cpu, "CPU 位图");
                }
            }
            Console.WriteLine("PASS RDP canvas, idle screen and CPU/GPU bars follow light/dark/light changes.");
        }
        finally { window.Close(); }
    }

    private static NativeConnectionBar MakeBar(string details)
    {
        var bar = new NativeConnectionBar { Width = 500, Visibility = Visibility.Visible };
        bar.Update(details, false, NativeManualCondition.Locked, false);
        bar.ModeButton.Visibility = bar.ScaleButton.Visibility = Visibility.Visible;
        ((TextBlock)bar.ModeButton.Content).Text = "正常 ▾";
        bar.ScaleButton.Content = "等比完整";
        return bar;
    }

    private static void VerifyBar(NativeConnectionBar bar, string description)
    {
        Check(bar.Background, "DialogSurface");
        Check(bar.TakeoverButton.Background, "HoverFill");
        var labels = Labels(bar).Where(t => t.IsVisible).ToArray();
        foreach (string text in new[] { description, "正常 ▾", "等比完整", "桌面模式", "键鼠未接管" })
            Check(labels.Single(t => t.Text == text).Foreground, "TextPrimary");
    }

    private static IEnumerable<TextBlock> Labels(DependencyObject root)
    {
        if (root is TextBlock label) yield return label;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Labels(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    private static void Check(Brush brush, string key)
    {
        if (!ReferenceEquals(brush, Application.Current.FindResource(key)))
            throw new InvalidOperationException($"Expected current {key}, got {brush}.");
    }
}
