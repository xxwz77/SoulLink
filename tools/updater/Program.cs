using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Windows.Forms;
using SoulLink.Services;

namespace SoulLink.Updater
{
    /// <summary>
    /// 独立更新器：等主程序退出 → 解压更新包覆盖安装目录 → 重新启动。
    ///
    /// 之所以要独立进程：Windows 不允许覆盖正在运行的可执行文件。
    /// 主程序下载完新版本后启动本程序、随即退出，由本程序完成替换。
    ///
    /// ★ 支持更新**任意文件**（主程序、Agent、Broker 安装器、脚本等），
    ///   因为更新包是一个 zip，按包内相对路径覆盖到安装目录。
    ///
    /// ★ 安全措施：
    ///   1. 绝不允许包内路径跳出安装目录（zip-slip 防护）
    ///   2. 重命名正在使用的 exe 而非删除，失败可回滚
    ///   3. 全部替换成功后才清理备份
    ///
    /// 用法：
    ///   SoulLink.Updater.exe --pid 1234 --root "C:\...\SoulLink" --package "%TEMP%\pkg.zip"
    /// </summary>
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            string? pidText = null, rootDir = null, package = null;
            string exeName = "SoulLink.exe";
            for (int i = 0; i < args.Length - 1; i++)
            {
                switch (args[i])
                {
                    case "--pid": pidText = args[++i]; break;
                    case "--root": rootDir = args[++i]; break;
                    case "--package": package = args[++i]; break;
                    case "--exe": exeName = args[++i]; break;
                }
            }

            if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(package))
                return ShowError("更新参数不完整，无法继续。");
            rootDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDir));
            if (!Directory.Exists(rootDir))
                return ShowError("找不到程序安装目录。");
            ApplicationLog.Configure(rootDir);
            if (!File.Exists(package))
                return ShowError("找不到已下载的更新包。");
            if (Path.GetFileName(exeName) != exeName || exeName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || !exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return ShowError("无法识别要更新的程序文件。");

            ApplicationLog.Write("updater", $"开始更新 {exeName}。");
            if (!int.TryParse(pidText, out int pid) || pid <= 0 || !WaitForExit(pid, TimeSpan.FromSeconds(30)))
                return ShowError("SoulLink 尚未退出，请关闭主程序后重新检查更新。");

            try
            {
                ApplyPackage(package, rootDir, exeName);
            }
            catch (Exception ex)
            {
                return ShowError("更新失败，已尝试回滚。\n\n" + ex.Message);
            }

            InstallLayout.TryOrganize(rootDir);
            // 4. 清理备份与临时文件
            try
            {
                File.Delete(package);
                string pkgDir = Path.GetDirectoryName(package) ?? "";
                if (Path.GetFileName(pkgDir).StartsWith("SoulLinkUpdate-", StringComparison.Ordinal)
                    && Directory.Exists(pkgDir) && !Directory.EnumerateFileSystemEntries(pkgDir).Any())
                    Directory.Delete(pkgDir);
            }
            catch { }

            // 5. 重启
            try
            {
                string mainExe = Path.Combine(rootDir, exeName);
                using var restarted = Process.Start(UpdateRestartContext.CreateMainStartInfo(mainExe, rootDir));
                if (restarted == null) throw new IOException("无法启动更新后的 SoulLink。");
                ApplicationLog.Write("updater", $"已完成更新并启动 {exeName}。");
            }
            catch (Exception ex)
            {
                return ShowError("更新已完成，但无法自动启动程序：\n" + ex.Message);
            }

            return 0;
        }

        private static void ApplyPackage(string package, string rootDir, string exeName)
        {
            var work = Directory.CreateTempSubdirectory("SoulLinkUpdateStage-");
            var changed = new List<(string Destination, string? Backup)>();
            string suffix = ".old-" + Guid.NewGuid().ToString("N");
            try
            {
                string lockPath = Path.Combine(rootDir, ".soullink-update.lock");
                EnsureUnlinkedPath(lockPath);
                using var installLock = new FileStream(lockPath, FileMode.CreateNew,
                    FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                ZipFile.ExtractToDirectory(package, work.FullName);
                var main = new FileInfo(Path.Combine(work.FullName, "SoulLink.exe"));
                if (!main.Exists || main.Length == 0) throw new IOException("更新包缺少主程序。");
                var files = PlanPackageFiles(work.FullName, rootDir, exeName);
                try
                {
                    foreach (var (source, destination) in files)
                    {
                        EnsureUnlinkedPath(destination);
                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        string? backup = File.Exists(destination) ? destination + suffix : null;
                        if (backup != null) File.Move(destination, backup);
                        changed.Add((destination, backup));
                        File.Copy(source, destination);
                    }
                }
                catch
                {
                    for (int i = changed.Count - 1; i >= 0; i--)
                    {
                        var (destination, backup) = changed[i];
                        try
                        {
                            File.Delete(destination);
                            if (backup != null) File.Move(backup, destination);
                        }
                        catch (Exception error)
                        {
                            ApplicationLog.Write("updater", $"无法回滚 {Path.GetRelativePath(rootDir, destination)}：{error.Message}");
                        }
                    }
                    throw;
                }
                foreach (var (_, backup) in changed)
                    if (backup != null) try { File.Delete(backup); } catch { }
            }
            finally { try { work.Delete(recursive: true); } catch { } }
        }

        private static List<(string Source, string Destination)> PlanPackageFiles(string staging, string rootDir, string exeName)
        {
            var protectedPaths = new List<string>
            {
                Path.Combine(rootDir, "data"),
                Path.Combine(rootDir, "config.json"),
                Path.Combine(rootDir, "config.portable.json")
            };
            string logDirectory = Path.Combine(rootDir, "LOG");
            string? selectedData = GetProtectedPath("SOULLINK_DATA_DIR");
            string? selectedConfig = GetProtectedPath("SOULLINK_CONFIG");
            if (selectedData != null) protectedPaths.Add(selectedData);
            if (selectedConfig != null) protectedPaths.Add(selectedConfig);
            var files = new List<(string Source, string Destination)>();
            foreach (string source in Directory.EnumerateFileSystemEntries(staging, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(staging, source);
                string destination = Path.Combine(rootDir, relative.Equals("SoulLink.exe", StringComparison.OrdinalIgnoreCase)
                    ? exeName : relative);
                bool isDirectory = Directory.Exists(source);
                if (IsWithin(destination, logDirectory))
                    throw new IOException("更新包尝试覆盖运行日志，已取消安装。");
                if (protectedPaths.Any(path => IsWithin(destination, path) || !isDirectory && IsWithin(path, destination)))
                    throw new IOException("更新包尝试覆盖用户数据，已取消安装。");

                EnsureUnlinkedPath(destination);
                if (!isDirectory) files.Add((source, destination));
            }
            return files;
        }

        private static string? GetProtectedPath(string variable)
        {
            string? path = Environment.GetEnvironmentVariable(variable);
            return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
        }

        private static bool IsWithin(string path, string directory)
        {
            string relative = Path.GetRelativePath(directory, path);
            return !Path.IsPathRooted(relative) && relative != ".."
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }

        private static void EnsureUnlinkedPath(string path)
        {
            for (string? candidate = path; candidate != null; candidate = Path.GetDirectoryName(candidate))
            {
                try
                {
                    if ((File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("更新目标包含链接，已取消安装。");
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }

        /// <summary>等待指定进程退出。返回 true = 已退出（或本就不存在）。</summary>
        private static bool WaitForExit(int pid, TimeSpan timeout)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                return p.WaitForExit((int)timeout.TotalMilliseconds);
            }
            catch (ArgumentException) { return true; }   // 进程不存在 = 已退出
            catch { return false; }
        }

        private static int ShowError(string message)
        {
            ApplicationLog.Write("updater", message);
            MessageBox.Show(message, "SoulLink 更新",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
    }
}
