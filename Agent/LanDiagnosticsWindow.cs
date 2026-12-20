using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SoulLink.Agent;

// Opened only by the interactive diagnostic command. The regular agent never constructs a form.
internal static class LanDiagnosticsWindow
{
    internal static int Show(string pairingPath)
    {
        int result = 4;
        var uiThread = new Thread(() => result = Run(pairingPath));
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();
        uiThread.Join();
        return result;
    }

    private static int Run(string pairingPath)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        using var window = new Form { Text = "SoulLink · 局域网连接诊断", StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(660, 390), MinimumSize = new Size(480, 320), AutoScaleMode = AutoScaleMode.Dpi };
        using var life = new CancellationTokenSource();
        var text = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
            AccessibleName = "诊断报告", BackColor = SystemColors.Window };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14), RowCount = 2, ColumnCount = 1 };
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
        var retry = new Button { Text = "重新诊断", AutoSize = true };
        var copy = new Button { Text = "复制报告", AutoSize = true };
        var save = new Button { Text = "保存报告…", AutoSize = true };
        actions.Controls.AddRange([retry, copy, save]);
        layout.Controls.Add(text, 0, 0);
        layout.Controls.Add(actions, 0, 1);
        window.Controls.Add(layout);
        int exitCode = 4;
        async Task Diagnose()
        {
            retry.Enabled = copy.Enabled = save.Enabled = false;
            copy.Text = "复制报告";
            text.Text = "正在被控端上检查配对文件、控制端的监听端口和证书…";
            try
            {
                var result = await Task.Run(() => LanDiagnostics.RunAsync(pairingPath, life.Token), life.Token);
                if (life.IsCancellationRequested) return;
                exitCode = result.Paired ? 0 : 4;
                text.Text = result.Report;
                copy.Enabled = save.Enabled = true;
            }
            catch (OperationCanceledException) when (life.IsCancellationRequested) { }
            catch (Exception) { if (!life.IsCancellationRequested) text.Text = "诊断未完成，请确认代理文件完整后重试。"; }
            finally { if (!life.IsCancellationRequested) retry.Enabled = true; }
        }
        window.FormClosing += (_, _) => life.Cancel();
        window.Shown += async (_, _) => await Diagnose();
        retry.Click += async (_, _) => await Diagnose();
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(text.Text); copy.Text = "已复制"; }
            catch (ExternalException) { MessageBox.Show(window, "剪贴板正忙，请重试或保存报告。", "复制报告"); }
        };
        save.Click += (_, _) =>
        {
            using var dialog = new SaveFileDialog { Filter = "文本文件 (*.txt)|*.txt", FileName = "SoulLink-连接诊断.txt" };
            if (dialog.ShowDialog(window) != DialogResult.OK) return;
            try { File.WriteAllText(dialog.FileName, text.Text, new UTF8Encoding(true)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { MessageBox.Show(window, "无法写入，请选择当前用户有权限的目录。", "保存报告"); }
        };
        Application.Run(window);
        return exitCode;
    }
}
