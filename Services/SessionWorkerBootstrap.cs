using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

// A signed worker still uses the host's --system-run bootstrap and its token checks. Only
// the transport changes: a demand-only task has no clock trigger and no combined /TR field.
internal sealed class SessionWorkerBootstrap
{
    private const int CreateOnly = 2, DontGrantPrincipal = 0x10, ServiceAccount = 5, Highest = 1;
    private const string SystemAccount = "S-1-5-18";
    private const string TaskAcl = "D:P(A;;FA;;;SY)(A;;FA;;;BA)";
    private readonly string taskName = AppIdentity.TaskPrefix + Guid.NewGuid().ToString("N");
    private int error;
    internal string Stage { get; private set; } = "authorization";
    internal string Hint => Stage switch
    {
        "authorization" => "请核对目标登录会话及当前账号的执行权限。",
        "elevation" => "请以管理员身份启动主程序。",
        "image" => "请检查主程序及已签名工作进程的安装路径和读取权限。",
        "request" => "请检查工作目录的写入权限和剩余空间。",
        "connect" or "register" => "请检查 Windows 任务计划程序服务和任务创建权限。",
        "run" or "receipt" => "未确认启动结果，请检查任务计划程序历史记录和目标会话，请勿重复投送。",
        "target-admin" => "目标登录会话没有通过管理员权限核验，请核对目标账号权限。",
        "target-session" => "请核对目标账号是否仍在原 Windows 会话中登录。",
        _ => "请检查目标会话和工作进程的启动权限。"
    };
    internal string Diagnostic => $"stage={Stage} hresult=0x{error:X8} hint={Hint}";

    internal async Task<SystemLauncher.Result> LaunchAsync(SystemLauncher.Job job, Func<bool> authorized, CancellationToken ct)
    {
        string? requestDir = null;
        try
        {
            Stage = "elevation";
            if (!SystemLauncher.IsElevated) return SystemLauncher.Result.Fail(Hint);
            Stage = "image";
            string host = SystemLauncher.ResolveSelfExe();
            if (!string.Equals(host, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ||
                !ValidPath(host) || !ValidPath(job.WorkingDir) || !File.Exists(job.ExePath) ||
                job.SessionId <= 0 || string.IsNullOrEmpty(job.ExpectedOwnerSid) || !job.RequireElevated ||
                job.ExePath != Path.Combine(job.WorkingDir, CommunityModulePackage.WorkerEntry[7..]))
                return SystemLauncher.Result.Fail(Hint);
            using var image = File.Open(host, FileMode.Open, FileAccess.Read, FileShare.Read);
            Stage = "request";
            // The parent is the fresh, protected directory of this verified module. Keep the
            // request and receipt inaccessible to other session users, including the worker.
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            foreach (var id in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
                acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(id, null), FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            var dir = new DirectoryInfo(Path.Combine(job.WorkingDir, Guid.NewGuid().ToString("N")));
            dir.Create(acl);
            requestDir = dir.FullName;
            string request = Path.Combine(requestDir, "job.json");
            job.ResultPath = Path.Combine(requestDir, "res.json");
            using (var output = new FileStream(request, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, job);
            using var pin = File.OpenRead(request);
            return await Task.Run(() => SubmitAsync(Connect, host, request, job.ResultPath, authorized, ct), ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ApplicationLog.Write("app", $"session={job.SessionId} worker=launch-cancelled stage={Stage}");
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or COMException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            error = ex.HResult;
            return SystemLauncher.Result.Fail(Hint);
        }
        finally
        {
            if (requestDir != null)
            {
                try { Directory.Delete(requestDir, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { ApplicationLog.Write("app", $"session={job.SessionId} worker=request-cleanup hresult=0x{ex.HResult:X8}"); }
            }
        }
    }

    // Task Scheduler expands environment variables and task parameters before executing.
    internal static bool ValidPath(string path) => Path.IsPathFullyQualified(path) &&
        !path.Contains('%') && !path.Contains("$(", StringComparison.Ordinal) && !path.Contains('"');

    private static object Connect()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException();
        dynamic scheduler = Activator.CreateInstance(type) ?? throw new InvalidOperationException();
        scheduler.Connect();
        return scheduler;
    }

    internal async Task<SystemLauncher.Result> SubmitAsync(Func<object> connect, string host, string request, string receipt,
        Func<bool> authorized, CancellationToken ct)
    {
        bool Current()
        {
            Stage = "authorization";
            ct.ThrowIfCancellationRequested();
            return authorized();
        }
        if (!Current()) return SystemLauncher.Result.Fail(Hint);
        Stage = "connect";
        dynamic scheduler = connect();
        dynamic folder = scheduler.GetFolder("\\");
        Stage = "register";
        dynamic definition = scheduler.NewTask(0);
        definition.Principal.UserId = SystemAccount;
        definition.Principal.LogonType = ServiceAccount;
        definition.Principal.RunLevel = Highest;
        definition.Settings.AllowDemandStart = true;
        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.StopIfGoingOnBatteries = false;
        dynamic action = definition.Actions.Create(0);
        action.Path = host;
        action.Arguments = "--system-run \"" + request + "\"";
        if (!Current()) return SystemLauncher.Result.Fail(Hint);
        Stage = "register";
        dynamic task = folder.RegisterTaskDefinition(taskName, definition, CreateOnly | DontGrantPrincipal,
            SystemAccount, null, ServiceAccount, TaskAcl);
        try
        {
            if (!Current()) return SystemLauncher.Result.Fail(Hint);
            Stage = "run";
            _ = task.Run(null);
            // From here there can be no retry, even if the RPC or receipt was lost.
            Stage = "receipt";
            while (true)
            {
                await Task.Delay(120, ct).ConfigureAwait(false);
                if (!File.Exists(receipt)) continue;
                SystemLauncher.Job? result;
                try { result = JsonSerializer.Deserialize<SystemLauncher.Job>(File.ReadAllBytes(receipt)); }
                catch (Exception ex) when (ex is IOException or JsonException) { continue; }
                if (result == null) return SystemLauncher.Result.Fail(Hint);
                var parts = result.Arguments?.Split('|', 3);
                if (parts is ["OK", var text, _] && int.TryParse(text, out int pid) && pid > 0 && pid == result.SessionId)
                    return new SystemLauncher.Result { Ok = true, Pid = pid };
                if (!string.IsNullOrEmpty(result.ExePath))
                    Stage = result.ExePath switch
                    {
                        var s when s.StartsWith("目标会话令牌不具备管理员权限", StringComparison.Ordinal)
                            || s.StartsWith("目标程序令牌未通过管理员校验", StringComparison.Ordinal) => "target-admin",
                        var s when s.StartsWith("WTSQueryUserToken", StringComparison.Ordinal)
                            || s.StartsWith("目标会话用户已改变", StringComparison.Ordinal) => "target-session",
                        _ => "bootstrap"
                    };
                return SystemLauncher.Result.Fail(Hint);
            }
        }
        finally
        {
            try { folder.DeleteTask(taskName, 0); }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException
                or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            { ApplicationLog.Write("app", $"worker=task-cleanup hresult=0x{ex.HResult:X8}"); }
        }
    }
}
