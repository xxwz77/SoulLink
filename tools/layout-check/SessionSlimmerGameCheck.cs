using SoulLink.Services;
using static SoulLink.Services.SessionSlimmer;

#if CHECK_NATIVE_SLIMMER
Console.WriteLine("PASS: native slimmer and game service compiled together without invoking process APIs.");
#else
const string user = "fixture-child";
string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
string apps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
var login = new RdpSessionOperation.Session(51, "fixture-sid", 1000, 2, "RDP-Tcp#19", "Active");
string Package(string folder, string exe) => Path.Combine(apps, folder, exe + ".exe");

var gameBar = new GameProcess(100, "GameBar", Package("Microsoft.XboxGamingOverlay_1_x64__8wekyb3d8bbwe", "GameBar"), 1001);
var help = new GameProcess(101, "GetHelp", Package("Microsoft.GetHelp_1_x64__8wekyb3d8bbwe", "GetHelp"), 1002);
var feedback = new GameProcess(102, "PilotshubApp", Package("Microsoft.WindowsFeedbackHub_1_x64__8wekyb3d8bbwe", "PilotshubApp"), 1003);
var search = new GameProcess(103, "SearchHost", Path.Combine(windows, "SystemApps", "MicrosoftWindows.Client.CBS_cw5n1h2txyewy", "SearchHost.exe"), 1004);
var widgets = new GameProcess(104, "Widgets", Path.Combine(apps, "MicrosoftWindows.Client.WebExperience_1_x64__cw5n1h2txyewy", "Dashboard", "Widgets.exe"), 1005);
var storefront = new GameProcess(105, "WinStore.App", Package("Microsoft.WindowsStore_1_x64__8wekyb3d8bbwe", "WinStore.App"), 1006);
var protectedApp = new GameProcess(106, "GetHelp", Package("Microsoft.GetHelp_2_x64__8wekyb3d8bbwe", "GetHelp"), 1007);

Reset(login, user, [
    gameBar, help, feedback, search, widgets, storefront,
    gameBar with { Pid = 107, Path = Package("Unrelated.App_1_x64__8wekyb3d8bbwe", "GameBar") },
    help with { Pid = 108, Path = Path.Combine(windows, "Temp", "GetHelp.exe") },
    protectedApp,
    widgets with { Pid = 109, Path = Path.Combine(apps + "-spoof", "MicrosoftWindows.Client.WebExperience_1_x64__cw5n1h2txyewy", "Widgets.exe") },
    feedback with { Pid = 110, Started = 999 },
    new(111, "CrossDeviceService", Path.Combine(windows, "System32", "CrossDeviceService.exe"), 1001),
    new(112, "WidgetService", Path.Combine(windows, "System32", "WidgetService.exe"), 1001),
    new(113, "PhoneExperienceHost", Path.Combine(windows, "System32", "PhoneExperienceHost.exe"), 1001),
    new(114, "msedgewebview2", Path.Combine(windows, "System32", "msedgewebview2.exe"), 1001),
    new(115, "BetterGI", Path.Combine(windows, "System32", "BetterGI.exe"), 1001),
]);
BrokerProgramProtocol.UnprotectedPath = protectedApp.Path;
App.Config.Settings.SessionSlimKillList.AddRange(["BetterGI", "msedgewebview2", "CrossDeviceService"]);
App.Config.Settings.SessionSlimDisabled.Add("winstore.app.exe");
var preview = PreviewGame(login, user);
Check(preview.Valid && preview.Any && Operations.Count == 0, "preview only reads the fixture");
Check(preview.Targets.Select(item => item.Pid).SequenceEqual([100, 101, 102, 103, 104]),
    "only protected, recognized Windows images are selected, independent of the custom list");
Check(preview.Message.Contains("仅暂时回收工作集") && preview.Message.Contains("游戏栏") &&
    preview.Message.Contains("已跳过 5 个"), "preview separates cleanup actions and identifies excluded candidates");

Running[help.Pid] = help with { Started = 5002 };
App.Config.Settings.SessionSlimDisabled.Add("pilotshubapp.exe");
var first = ApplyGame(login, user, preview, () => true);
Check(first.Killed == 1 && first.Names.Count == 3 && Operations.SequenceEqual(["end:100", "trim:103", "trim:104"]),
    "apply keeps the preview boundary and skips reused PID, newly disabled and ineligible processes");
Check(first.Message.Contains("已对 2 个进程") && !ApplyGame(login, user, preview, () => true).Names.Any() && Operations.Count == 3,
    "a confirmed preview can be used once and reports only confirmed actions");

var previous = PreviewGame(login, user);
CurrentLogin = login with { LogonTime = 2000 };
Check(ApplyGame(login, user, previous, () => true).Names.Count == 0 &&
    PreviewGame(login with { State = "Disc" }, user).Valid == false,
    "different login generation or disconnected RDP is refused");

Reset(login, user, [search, widgets]);
var trims = PreviewGame(login, user);
AfterOperation = () => Permission = false;
var partial = ApplyGame(login, user, trims, () => Permission);
Check(partial.Killed == 0 && partial.Names.Count == 1 && Operations.SequenceEqual(["trim:103"]) &&
    partial.Message.Contains("游戏精简已停止"), "revocation stops a pure-trim batch and reports the one completed action");

Reset(login, user, [gameBar]);
var toReject = PreviewGame(login, user);
BeforeNativeCommit = () => Permission = false;
Check(!ApplyGame(login, user, toReject, () => Permission).Names.Any() && Operations.Count == 0,
    "authorization is checked again after reopening the process and before changing it");
Check(!PreviewGame(login, "other-fixture-user").Valid, "configured username must match the verified SID");
Privileged = false;
Check(!PreviewGame(login, user).Valid, "administrative capability is required");
Privileged = true;
App.Config.Settings.SessionSlimKillEnabled = false;
Check(!PreviewGame(login, user).Valid, "the cleanup switch disables game slimming");
Console.WriteLine("PASS: game slimming preview, protected paths, disabled items, SID/login and PID changes, one-shot execution and revocation.");

static void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
}
#endif

namespace SoulLink.Services
{
    internal static class RdpSessionOperation
    {
        internal sealed record Session(int Id, string OwnerSid, long LogonTime, short Protocol, string Station, string State);
        internal static bool IsDesktopExiting => false;
        internal static bool IsAuthorized(Func<bool>? authorize) => authorize?.Invoke() != false;
#if CHECK_NATIVE_SLIMMER
        internal static string? ResolveOwner(string user) => null;
        internal static Session? Inspect(int id, bool requireActualDisconnectedState) => null;
        internal static bool IsSafeRdp(Session session, uint console) => false;
#else
        internal static string? ResolveOwner(string user)
            => user == SessionSlimmer.CurrentUser ? SessionSlimmer.CurrentLogin?.OwnerSid : null;
#endif
    }
    internal static class BrokerProgramProtocol
    {
        internal static string? UnprotectedPath = null;
        internal static bool IsProtectedImage(string path) => path != UnprotectedPath;
    }
    internal static class App
    {
        internal static FixtureConfig Config = new();
    }
    internal sealed class FixtureConfig
    {
        internal FixtureSettings Settings { get; } = new();
#if CHECK_NATIVE_SLIMMER
        internal List<SoulLink.Models.Account> Accounts { get; } = [];
#endif
    }
    internal sealed class FixtureSettings
    {
        internal bool SessionSlimKillEnabled = true;
        internal List<string> SessionSlimDisabled = [];
        internal List<string> SessionSlimKillList = [];
        internal Dictionary<string, string> BgiPaths = [];
    }
    public static partial class SessionSlimmer
    {
        public sealed class Result
        {
            public int Killed { get; set; }
            public List<string> Names { get; } = [];
            public string Message { get; set; } = "";
        }

        private static readonly Lock KillListGate = new();
        private static readonly HashSet<string> NeverKill = new(StringComparer.OrdinalIgnoreCase) { "BetterGI", "msedgewebview2" };
#if CHECK_NATIVE_SLIMMER
        private static readonly string[] SafeToKill = [];
        private static HashSet<string> EffectiveKillNameSet() => [];
        private static bool IsProtected(string name) => NeverKill.Contains(name);
        public sealed class SessionStat
        {
            public int SessionId, Total, Killable, PolicyOnly, Unverified;
            public long TotalBytes, KillableBytes, PolicyOnlyBytes;
            public bool OwnerVerified;
            internal List<SoulLink.Models.RemoteProcess> CleanupTargets { get; } = [];
            internal Dictionary<string, (int Count, long Bytes)> KillableDetail { get; } = [];
        }
        internal static string Normalize(string? value) => value ?? "";
#else
        internal static RdpSessionOperation.Session? CurrentLogin;
        internal static string CurrentUser = "";
        internal static bool Privileged, Permission;
        internal static Action? BeforeNativeCommit, AfterOperation;
        internal static Dictionary<int, GameProcess> Running { get; private set; } = [];
        internal static List<string> Operations { get; } = [];

        internal static void Reset(RdpSessionOperation.Session login, string user, GameProcess[] processes)
        {
            CurrentLogin = login;
            CurrentUser = user;
            Privileged = Permission = true;
            BeforeNativeCommit = AfterOperation = null;
            Running = processes.ToDictionary(process => process.Pid);
            Operations.Clear();
            App.Config = new();
        }

        internal static string Normalize(string? value) =>
            value is { } name && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : value ?? "";
        private static bool HasGameSlimPrivileges() => Privileged;
        private static bool IsCurrentSlimLogin(RdpSessionOperation.Session login) => CurrentLogin == login;
        private static string? SessionOwnerSid(int sessionId, string user) =>
            CurrentLogin?.Id == sessionId && CurrentUser == user ? CurrentLogin.OwnerSid : null;
        private static List<GameProcess> ReadGameProcesses(RdpSessionOperation.Session login, HashSet<string> enabled, out int unreadable)
        {
            unreadable = 0;
            return Running.Values.Where(process => enabled.Contains(process.Name)).ToList();
        }
        private static bool TryEndProcess(int pid, int sessionId, string owner, string name, long started, string path,
            out string error, Func<bool> authorized)
            => ApplyFake(new(pid, name, path, started), sessionId, owner, false, authorized, out error);
        private static bool TryTrimGameProcess(GameProcess target, RdpSessionOperation.Session login, Func<bool> authorized, out string error)
            => ApplyFake(target, login.Id, login.OwnerSid, true, authorized, out error);

        private static bool ApplyFake(GameProcess target, int sessionId, string owner, bool trim, Func<bool> authorized, out string error)
        {
            BeforeNativeCommit?.Invoke();
            error = "mock identity or authorization changed";
            if (!authorized() || CurrentLogin?.Id != sessionId || CurrentLogin.OwnerSid != owner ||
                Running.GetValueOrDefault(target.Pid) != target) return false;
            Operations.Add($"{(trim ? "trim" : "end")}:{target.Pid}");
            AfterOperation?.Invoke();
            return true;
        }
#endif
    }
}

#if CHECK_NATIVE_SLIMMER
namespace SoulLink.Services
{
    internal static class SessionService
    {
        internal static string BareName(string user) => user;
    }
    internal static class WtsSessionQuery
    {
        internal static (string User, string Domain) AccountForSession(int id) => ("", "");
    }
    internal static class AccountScope
    {
        internal static bool IsPrimaryUser(string user) => true;
    }
    internal static class BrokerSecurity
    {
        internal static string ReadUserSid(IntPtr token) => "";
    }
}
namespace SoulLink.Models
{
    public sealed class Account
    {
        public string? UserName { get; set; }
    }
    public sealed class SessionInfo
    {
        public int Id { get; set; }
        public bool IsConsoleSession { get; set; }
        public string UserName { get; set; } = "";
    }
    public sealed class RemoteProcess
    {
        public int Pid { get; set; }
        public string Name { get; set; } = "";
        public string? ExePath { get; set; }
        public long StartFileTime { get; set; }
    }
}
#endif
