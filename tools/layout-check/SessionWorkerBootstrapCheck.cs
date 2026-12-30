using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static class Check
{
    static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("worker bootstrap regression");
    }

    public static async Task Main()
    {
        string exe = @"D:\Program Files\测试 " + new string('a', 152) + @"\SoulLink.exe";
        string request = @"D:\Program Files\SoulLink-Worker-" + Guid.NewGuid().ToString("N") +
            @"\" + Guid.NewGuid().ToString("N") + @"\job.json";
        Require(exe.Length + request.Length > 261 && SessionWorkerBootstrap.ValidPath(exe));
        Require(!SessionWorkerBootstrap.ValidPath(@"D:\%TEMP%\SoulLink.exe") &&
            !SessionWorkerBootstrap.ValidPath(@"D:\$(Arg0)\SoulLink.exe"));
        string reply = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            foreach (var scenario in new[] { "ok", "invalid", "denied", "session", "before", "revoked", "register",
                "run", "cancel", "missing", "other" })
            {
                var fake = new Scheduler { Mode = scenario };
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                fake.Started = () =>
                {
                    if (scenario == "missing") { stop.Cancel(); return; }
                    var receipt = scenario switch
                    {
                        "denied" => new SystemLauncher.Job { ExePath = "目标会话令牌不具备管理员权限（PRIVATE）" },
                        "session" => new SystemLauncher.Job { ExePath = "WTSQueryUserToken 失败（PRIVATE）" },
                        "other" => new SystemLauncher.Job { ExePath = "PRIVATE" },
                        _ => new SystemLauncher.Job { SessionId = scenario == "invalid" ? 101 : 100, Arguments = "OK|100|PRIVATE" }
                    };
                    File.WriteAllBytes(reply, JsonSerializer.SerializeToUtf8Bytes(receipt));
                };
                if (scenario == "cancel") fake.Registered = stop.Cancel;
                var launch = new SessionWorkerBootstrap();
                bool Authorized() => scenario != "before" && !(scenario == "revoked" && fake.Created);
                try
                {
                    var result = await launch.SubmitAsync(() => fake, exe, request, reply, Authorized, stop.Token);
                    Require((result.Ok && result.Pid == 100) == (scenario == "ok"));
                    Require(scenario is not ("register" or "run" or "cancel" or "missing"));
                }
                catch (COMException) when (scenario is "register" or "run") { Require(launch.Stage == scenario); }
                catch (OperationCanceledException) when (scenario is "cancel" or "missing") { }
                Require(!launch.Diagnostic.Contains("PRIVATE"));
                Require(launch.Stage == (scenario switch
                {
                    "before" or "revoked" or "cancel" => "authorization", "denied" => "target-admin",
                    "session" => "target-session", "other" => "bootstrap", "register" or "run" => scenario, _ => "receipt"
                }));
                Require(fake.Starts == (scenario is "revoked" or "before" or "register" or "cancel" ? 0 : 1));
                Require(fake.Created == (scenario is not ("before" or "register")) && fake.Deleted == fake.Created);
                if (fake.Created)
                    Require(fake.Path == exe && fake.Arguments == "--system-run \"" + request + "\"" &&
                        fake.UserId == "S-1-5-18" && fake.LogonType == 5 && fake.RunLevel == 1 &&
                        fake.AllowDemandStart && !fake.DisallowStartIfOnBatteries && !fake.StopIfGoingOnBatteries);
                File.Delete(reply);
            }
            Console.WriteLine("PASS 11 offline worker scheduler scenarios; no Windows task or process launched");
        }
        finally { File.Delete(reply); }
    }

    internal sealed class Scheduler
    {
        public string Mode = "", Path = "", Arguments = "", UserId = "", TaskName = "";
        public int LogonType, RunLevel, Starts;
        public bool Created, Deleted, AllowDemandStart, DisallowStartIfOnBatteries = true, StopIfGoingOnBatteries = true;
        public Action? Started, Registered;
        public Scheduler GetFolder(string name) => name == "\\" ? this : throw new Exception();
        public Scheduler NewTask(int flags) => flags == 0 ? this : throw new Exception();
        public Scheduler Create(int kind) => kind == 0 ? this : throw new Exception();
        public Scheduler Principal => this;
        public Scheduler Settings => this;
        public Scheduler Actions => this;
        public Scheduler RegisterTaskDefinition(string name, object task, int flags, string sid, object? pwd, int type, string acl)
        {
            Require(!Created && name.StartsWith(AppIdentity.TaskPrefix) && task == this && flags == 18 &&
                sid == "S-1-5-18" && pwd == null && type == 5 && acl == "D:P(A;;FA;;;SY)(A;;FA;;;BA)");
            if (Mode == "register") throw new COMException("PRIVATE");
            Created = true;
            TaskName = name;
            Registered?.Invoke();
            return this;
        }
        public object Run(object? args)
        {
            Require(args == null && Created && ++Starts == 1);
            if (Mode == "run") throw new COMException("PRIVATE");
            Started!();
            return this;
        }
        public void DeleteTask(string name, int flags)
        {
            Require(Created && !Deleted && TaskName == name && flags == 0);
            Deleted = true;
        }
    }
}

internal static class AppIdentity { internal const string TaskPrefix = "Offline."; }
internal static class ApplicationLog { internal static void Write(string component, string line) => throw new Exception(); }
internal static class CommunityModulePackage { internal const string WorkerEntry = "worker/SoulLink.Worker.exe"; }
internal static class SystemLauncher
{
    internal static bool IsElevated => throw new Exception();
    internal static string ResolveSelfExe() => throw new Exception();
    internal sealed class Result
    {
        public bool Ok { get; set; }
        public int Pid { get; set; }
        internal static Result Fail(string message) => new();
    }
    internal sealed class Job
    {
        public int SessionId { get; set; }
        public bool RequireElevated { get; set; }
        public string ExpectedOwnerSid { get; set; } = "";
        public string WorkingDir { get; set; } = "";
        public string ExePath { get; set; } = "";
        public string Arguments { get; set; } = "";
        public string ResultPath { get; set; } = "";
    }
}
