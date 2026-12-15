using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using SoulLink.Services;

namespace SoulLink.Updater;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string? pidText = null, rootDir = null, package = null;
        string exeName = "SoulLink.exe";
        bool recoverOnly = false, quiet = false, loginUpdate = false, restored = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pid" when i + 1 < args.Length: pidText = args[++i]; break;
                case "--root" when i + 1 < args.Length: rootDir = args[++i]; break;
                case "--package" when i + 1 < args.Length: package = args[++i]; break;
                case "--exe" when i + 1 < args.Length: exeName = args[++i]; break;
                case "--rollback": recoverOnly = true; break;
                case "--quiet": quiet = true; break;
                case "--login-update": loginUpdate = true; break;
            }
        }
        if (string.IsNullOrWhiteSpace(rootDir) || !recoverOnly && string.IsNullOrWhiteSpace(package))
            return ShowError("更新参数不完整，无法继续。", quiet);
        if (Path.GetFileName(exeName) != exeName || exeName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || !exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return ShowError("无法识别要更新的程序文件。", quiet);

        try
        {
            rootDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDir));
            if (!Directory.Exists(rootDir) || !InstallLayout.IsUnlinkedPath(rootDir))
                return ShowError("找不到可用的程序安装目录。", quiet);
            ApplicationLog.Configure(rootDir);
            ApplicationLog.Write("updater", recoverOnly ? $"检查 {exeName} 的更新恢复。" : $"开始更新 {exeName}。");
            if (!int.TryParse(pidText, out int pid) || pid <= 0 || !WaitForExit(pid, TimeSpan.FromSeconds(30)))
                return ShowError("SoulLink 尚未退出，请关闭主程序后重新检查更新。", quiet);
            var transaction = new UpdateTransaction(rootDir, exeName);
            try { transaction.Apply(package, recoverOnly); }
            catch (Exception ex) when (loginUpdate && quiet && !recoverOnly && transaction.CanRestartOriginal)
            {
                restored = true;
                ApplicationLog.Write("updater", $"自启动更新失败，保留原版本继续启动。error={ex.GetType().Name}");
            }
        }
        catch (Exception ex)
        {
            return ShowError("更新未完成。\n\n" + ex.Message, quiet);
        }

        InstallLayout.TryOrganize(rootDir);
        if (!recoverOnly) DeleteDownloadedPackage(package!);
        try
        {
            string mainExe = Path.Combine(rootDir, exeName);
            using var restarted = Process.Start(UpdateRestartContext.CreateMainStartInfo(mainExe, rootDir));
            if (restarted == null) throw new IOException("无法启动 SoulLink。");
            ApplicationLog.Write("updater", restored ? $"已重新启动原版 {exeName}。" :
                recoverOnly ? $"恢复检查完成并启动 {exeName}。" : $"已完成更新并启动 {exeName}。");
        }
        catch (Exception ex)
        {
            return ShowError("安装文件处理已完成，但无法自动启动程序：\n" + ex.Message, quiet);
        }
        return 0;
    }

    private static void DeleteDownloadedPackage(string package)
    {
        try
        {
            string path = Path.GetFullPath(package);
            string directory = Path.GetDirectoryName(path)!;
            string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            if (!string.Equals(Path.GetDirectoryName(directory), temp, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(directory).StartsWith("SoulLinkUpdate-", StringComparison.Ordinal) ||
                !InstallLayout.IsUnlinkedPath(path)) return;
            File.Delete(path);
            if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool WaitForExit(int pid, TimeSpan timeout)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.WaitForExit((int)timeout.TotalMilliseconds);
        }
        catch (ArgumentException) { return true; }
        catch { return false; }
    }

    private static int ShowError(string message, bool quiet)
    {
        ApplicationLog.Write("updater", message);
        if (!quiet)
            MessageBox.Show(message, "SoulLink 更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return 1;
    }
}
