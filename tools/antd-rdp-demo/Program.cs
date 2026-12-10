using System;
using System.Windows.Forms;

namespace AntdRdpDemo;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        ApplicationConfiguration.Initialize();
        AntdUI.Config.IsDark = true;
        Application.Run(new MainForm());
    }
}
