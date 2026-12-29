#nullable enable
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Relay;

internal static partial class SessionProgramLaunch
{
    // The host sends exactly one request. EOF also covers cancellation, a revoked session and a host crash.
    private static async Task WatchCommandPipeAsync(Stream pipe, CancellationTokenSource lifetime)
    {
        try { await pipe.ReadAsync(new byte[1], lifetime.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
    }

    internal static Reply ExecuteFlowCommand(string mode, string content, string directory, Func<bool> authorize,
        CancellationToken ct, Func<ProcessStartInfo, CancellationToken, int> run)
    {
        DirectoryInfo? temporary = null;
        string? script = null;
        try
        {
            if (ct.IsCancellationRequested || !authorize()) return new(false, NoDesktop);
            bool power = mode is "shutdown" or "restart";
            if (power && (content != "" || directory != "") ||
                !power && (string.IsNullOrWhiteSpace(content) || content.Contains('\0')))
                return new(false, "动作参数无效。");

            string? file = null;
            if (mode == "file" && (!SessionExplorer.TryNormalizePath(content.Trim().Trim('"'), out file) ||
                !file.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ||
                !RdpFileDropProtocol.IsLocalDrive(file[..3]) || !HasLocalAttributes(file, directory: false)))
                return new(false, "目标用户无法读取本机 BAT 文件。");

            directory = directory.Trim().Trim('"');
            if (directory.Length == 0)
                directory = power ? Environment.SystemDirectory : file != null ? Path.GetDirectoryName(file)!
                    : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!SessionExplorer.TryNormalizePath(directory, out directory) ||
                !RdpFileDropProtocol.IsLocalDrive(directory[..3]) || !Directory.Exists(directory))
                return new(false, "目标用户无法访问工作目录。");

            ProcessStartInfo Start(string program, string args) => new(Path.Combine(Environment.SystemDirectory, program), args)
            {
                WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true
            };
            ProcessStartInfo start;
            switch (mode)
            {
                case "shutdown":
                case "restart":
                    start = Start("shutdown.exe", mode == "shutdown" ? "/s /t 0" : "/r /t 0");
                    break;
                case "powershell":
                    // Keep the script out of command-line diagnostics and remove it before spawning any children.
                    start = Start(@"WindowsPowerShell\v1.0\powershell.exe",
                        "-NoLogo -NoProfile -NonInteractive -Command \"$scriptText=$env:SOULLINK_FLOW_PS; Remove-Item Env:SOULLINK_FLOW_PS; Invoke-Expression $scriptText\"");
                    start.Environment["SOULLINK_FLOW_PS"] = content;
                    break;
                case "cmd":
                    if (content.Trim().IndexOfAny(['\r', '\n']) >= 0) return new(false, "CMD 仅支持单行命令。");
                    start = Start("cmd.exe", "/d /v:off /s /c \"" + content.Trim() + "\"");
                    break;
                case "bat":
                    temporary = Directory.CreateTempSubdirectory("sl-flow-");
                    script = Path.Combine(temporary.FullName, "command.bat");
                    File.WriteAllText(script, "@chcp 65001 >nul\r\n" + content.ReplaceLineEndings("\r\n") + "\r\n",
                        new UTF8Encoding(false));
                    start = BuildHiddenCommand(directory, script);
                    break;
                case "file":
                    start = BuildHiddenCommand(directory, file!);
                    break;
                default:
                    return new(false, "未知的命令类型。");
            }

            using var pin = script == null && file == null ? null :
                File.Open(script ?? file!, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (ct.IsCancellationRequested || !authorize()) return new(false, NoDesktop);
            int exit = run(start, ct);
            string action = mode switch { "shutdown" => "关机", "restart" => "重启", _ => "Shell" };
            if (exit != 0) return new(false, $"{action}执行失败（退出码 {exit}）。");
            return new(true, power ? $"Windows 已接受整机{action}请求。" : "Shell 执行完成（退出码 0）。");
        }
        catch (OperationCanceledException) { return new(false, "命令已取消。"); }
        catch (Win32Exception ex) { return new(false, $"Windows 无法执行此动作（错误 {ex.NativeErrorCode}）。"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        { return new(false, "目标用户无法执行此动作，请检查文件和工作目录权限。"); }
        finally
        {
            try { if (script != null) File.Delete(script); temporary?.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static int RunCommandProcess(ProcessStartInfo start, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        try { process.WaitForExitAsync(ct).GetAwaiter().GetResult(); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
            }
            throw;
        }
        return process.ExitCode;
    }
}
