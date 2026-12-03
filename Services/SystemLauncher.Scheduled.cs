using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

public static partial class SystemLauncher
{
    private static int _repairingScheduledDeployment;

    internal static EngineState InspectScheduledDeployment(out string detail, out string tooltip)
    {
        var state = AgentSync.InspectScheduledAgent(out detail, out tooltip);
        var minimum = EngineComponentVersions.ReadMarker(Path.Combine(AppIdentity.ExeDir, EngineComponentVersions.AgentRequiredFile));
        if (minimum == null)
        {
            detail = "缺少随程序包提供的代理最低版本标记，请重新解压完整安装包。";
            return EngineState.AgentNeedsUpdate;
        }
        using var helper = SessionProgramDispatch.OpenHelper(out string path, out string error, minimum);
        if (helper == null)
        {
            tooltip += " · " + error;
            detail = error;
            return EngineState.AgentNeedsUpdate;
        }
        tooltip += " · 启动助手 " + EngineComponentVersions.Read(path, EngineComponentVersions.AgentFile)?.ToString(3);
        if (!IsElevated && state == EngineState.Ready)
        {
            detail = "计划任务需要管理员权限，请以管理员身份重启。";
            return EngineState.Error;
        }
        return state;
    }

    internal static async Task<(bool ok, string message)> RepairScheduledDeploymentAsync()
    {
        if (Interlocked.CompareExchange(ref _repairingScheduledDeployment, 1, 0) != 0)
            return (false, "计划任务组件正在修复。");
        try
        {
            if (App.Config.Settings.DeliveryMode != AgentDeliveryMode.SystemTask)
                return (false, "投送方式已更改，请重新检测。");
            var dir = AppIdentity.ExeDir;
            var minimum = EngineComponentVersions.ReadMarker(Path.Combine(dir, EngineComponentVersions.AgentRequiredFile));
            if (!EngineComponentVersions.MeetsMinimum(EngineComponentVersions.Read(AgentSync.SourceAgent, EngineComponentVersions.AgentFile), minimum)
                || minimum == null)
                return (false, "程序目录中的代理或版本标记不完整，请重新解压当前版本的完整安装包。");

            bool hasHelper;
            using (var helper = SessionProgramDispatch.OpenHelper(out _, out _, minimum)) hasHelper = helper != null;
            if (!hasHelper)
            {
                var setup = Path.Combine(dir, "tools", "SoulLink.BrokerSetup.exe");
                if (!File.Exists(setup)) return (false, "缺少启动助手安装工具，请重新解压完整安装包。");
                var start = new ProcessStartInfo(setup) { UseShellExecute = true, WorkingDirectory = dir };
                start.ArgumentList.Add("--install-scheduled-helper");
                if (!IsElevated) start.Verb = "runas";
                using var installer = Process.Start(start);
                if (installer == null) return (false, "启动助手安装工具未启动，请重试。");
                await installer.WaitForExitAsync();
                if (installer.ExitCode != 0)
                    return (false, installer.ExitCode switch
                    {
                        5 => "修复启动助手需要 Windows 管理员授权。",
                        7 => "随包启动助手或版本标记未通过校验，请重新解压完整安装包。",
                        8 => "安装目录的保护权限未通过检查。请查看设置中的日志。",
                        _ => $"启动助手安装失败（退出码 {installer.ExitCode}）。请查看设置中的日志。",
                    });
                using var verified = SessionProgramDispatch.OpenHelper(out _, out string failure, minimum);
                if (verified == null) return (false, failure);
            }
            if (App.Config.Settings.DeliveryMode != AgentDeliveryMode.SystemTask)
                return (false, "投送方式已更改，请重新检测。");
            if (!IsElevated) return (false, "启动助手已就绪。请以管理员身份重启后使用计划任务。");
            return await AgentSync.RepairScheduledAgentsAsync();
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            return (false, "已取消 Windows 授权。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            App.AppendErrorLog("ScheduledDeployment.Repair", error);
            return (false, "修复计划任务组件失败，请查看设置中的日志。");
        }
        finally { Volatile.Write(ref _repairingScheduledDeployment, 0); }
    }
}
