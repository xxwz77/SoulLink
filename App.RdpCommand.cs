using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink;

public partial class App
{
    internal bool RdpCommandHost { get; private set; }

    private static async Task<int> RunRdpCommandLineAsync(string[] args)
    {
        if (args is [_, "help" or "--help" or "-h"])
            return WriteRdpCommandResult(RdpCommand.Response(0, RdpCommand.Usage));
        if (args is not [_, var operation, var account] || RdpCommand.Parse(operation, account) is not { } command)
            return WriteRdpCommandResult(RdpCommand.Response(2, RdpCommand.Usage));

        try
        {
            bool cold = !Ipc.InstanceExists();
            if (cold)
            {
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true };
                start.ArgumentList.Add(RdpCommand.HostSwitch);
                start.ArgumentList.Add("--identity=" + AppIdentity.Name);
                using var host = Process.Start(start);
                if (host == null) return WriteRdpCommandResult(RdpCommand.Response(1, "无法启动 SoulLink 托盘宿主。"));
            }

            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var response = await Ipc.SendRdpCommandAsync(command.ToRequest(), cold ? 25000 : 8000, deadline.Token);
            return WriteRdpCommandResult(response?.Command == RdpCommand.Verb ? response
                : RdpCommand.Response(1, "当前 SoulLink 实例未返回 RDP 命令结果，请检查是否为支持此命令的版本。"));
        }
        catch (TimeoutException)
        {
            return WriteRdpCommandResult(RdpCommand.Response(1, "无法连接 SoulLink 的本机命令通道。"));
        }
        catch (OperationCanceledException)
        {
            return WriteRdpCommandResult(RdpCommand.Response(1, "等待 RDP 命令结果超时，请先核对会话状态。"));
        }
        catch (Exception ex)
        {
            ApplicationLog.Write("command", "RDP 命令通道 · 失败 · " + ex.GetType().Name);
            return WriteRdpCommandResult(RdpCommand.Response(1, "无法使用 SoulLink 的本机命令通道。"));
        }
    }

    private async Task<IpcResponse> HandleRdpCommandAsync(InvokeRequest request, bool sameWindowsUser)
    {
        if (!sameWindowsUser) return RdpCommand.Response(1, "请使用运行 SoulLink 的同一 Windows 用户执行命令。");
        if (RdpCommand.Parse(request.RdpOperation, request.RdpAccount) is not { } command)
            return RdpCommand.Response(2, RdpCommand.Usage);

        try
        {
            return await Dispatcher.InvokeAsync(async () =>
            {
                bool Allowed() => !_cts.IsCancellationRequested && Config.Settings.AllowRemoteInvoke;
                if (!Allowed()) return RdpCommand.Response(1, "设置中已禁止命令调用。");
                var candidates = Config.Accounts.Where(account => string.Equals(
                    command.Account.Contains('\\') || command.Account.Contains('@') ? account.UserName
                        : SessionService.BareName(account.UserName), command.Account, StringComparison.OrdinalIgnoreCase))
                    .Take(2).ToArray();
                if (candidates is not [var account])
                    return RdpCommand.Response(3, candidates.Length == 0 ? "找不到已配置的 RDP 账号。" : "有同名账号，请使用配置中的完整 Windows 登录名。");
                if (!AccountScope.IsAllowed(account) || !AccountScope.UsesLocalDelivery(account) || AccountScope.IsPrimaryUser(account))
                    return RdpCommand.Response(1, "命令仅适用于已配置的本机非控制台 RDP 账号。");

                if (_window == null) ShowMainWindowCore(startInTray: true);
                if (_window == null) return RdpCommand.Response(1, "无法初始化 SoulLink RDP 宿主。");
                var (ok, message) = await _window.ConsoleView.RunRdpCommandAsync(account, command.Operation, Allowed);
                ApplicationLog.Write("command", $"RDP {command.Operation} · {(ok ? "成功" : "失败")}", account.UserName);
                return RdpCommand.Response(ok ? 0 : 1, message);
            }).Task.Unwrap().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ApplicationLog.Write("command", $"RDP {command.Operation} · 失败 · {ex.GetType().Name}");
            return RdpCommand.Response(1, "RDP 命令未完成，请查看应用日志。");
        }
    }

    private static int WriteRdpCommandResult(IpcResponse response)
    {
        try
        {
            if (GetStdHandle(-11) == IntPtr.Zero && GetStdHandle(-12) == IntPtr.Zero)
                AttachConsole(uint.MaxValue);
            if (response.Ok ? Console.IsOutputRedirected : Console.IsErrorRedirected)
            {
                using var stream = response.Ok ? Console.OpenStandardOutput() : Console.OpenStandardError();
                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                writer.WriteLine(response.Message);
            }
            else (response.Ok ? Console.Out : Console.Error).WriteLine(response.Message);
        }
        catch (IOException) { }
        return response.ExitCode;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int handle);
}
