using SoulLink.CoopDogfood.Native;
using SoulLink.Models;

internal static class App
{
    internal static object Config { get; } = new();
    internal static bool IsCoopClient => false;
    internal static bool CoopClientAuthorized => true;
}

namespace SoulLink.Relay
{
    internal static class BgiSessionLaunch
    {
        internal static bool TryExecutable(string path, out string absolute)
        {
            absolute = path;
            return Path.IsPathFullyQualified(path);
        }
    }
}

namespace SoulLink.Services
{
    internal static class CoopMainOnlineRuntime
    {
        internal static AutomationFlow? Flow;
        internal static bool Available => true;
        internal static AutomationFlow? FindFlow(CoopMainOnlineKey key) => Flow?.Id == key.FlowId ? Flow : null;
    }

    internal static class CoopRideLaunch
    {
        internal sealed record LocalAccount(string Id, string UserName);
        private static readonly SemaphoreSlim Installation = new(1, 1);
        internal static LocalAccount[] LocalAccounts() => [new("local", "Ordinary Fixture User")];
        internal static SemaphoreSlim InstallationGate(string executable) => Installation;
    }

    internal static class BgiPathResolver
    {
        internal static string Executable = "";
        internal static string GetPath(string user) => Executable;
        internal static bool HasSharedBoundDirectory(string user, string executable) => false;
    }

    internal static class SessionService
    {
        internal sealed record Session(int Id);
        internal static int CurrentSessionId => 42;
        internal static Task<Session[]> QueryAsync() => Task.FromResult<Session[]>([new(CurrentSessionId)]);
        internal static Session? Find(Session[] sessions, string user) => sessions.SingleOrDefault();
    }

    public static partial class FlowRunner
    {
        internal static Func<bool> BindLocalSession(string id, int sessionId, object config, Func<bool> allowed, out string sid)
        {
            sid = "S-1-5-21-Fixture";
            return allowed;
        }
    }

    public static partial class BgiDataCenter
    {
        internal static string[] ListConfigs(string account, string type) => ["本车失败", "正常后续"];
    }

    internal static class SystemLauncher
    {
        internal sealed record Result(bool Ok, string Message);
        internal static readonly List<string> Launches = [];
        internal static Task<Result> LaunchRoleBgiAsync(int sessionId, string ownerSid, string exe, string arguments,
            string path, bool closeGame, int waitSeconds, Func<bool> allowed, CancellationToken ct)
        {
            if (!allowed()) return Task.FromResult(new Result(false, "Fixture rejected"));
            Launches.Add(arguments);
            return Task.FromResult(new Result(true, "Fixture started"));
        }
    }

    internal static class ApplicationLog
    {
        internal static void Write(string category, string text) { }
    }

    internal static class CoopModuleActivity
    {
        internal static void Write(string account, Guid seat, string action, string result, string? reason, int? sessionId = null) { }
    }
}

namespace SoulLink.Views
{
    internal sealed class CoopPresenceAccess(NativeCoopHost host, CoopSelection configured)
    {
        internal sealed record LocalRoleSettings(bool Main, string LocalAccountId);
        internal sealed record RoleStatus(LocalRoleSettings Settings, CoopPresenceRide? Ride, bool RideIsCurrent);
        internal sealed record Seat(CoopSelection Selection);
        internal NativeCoopHost Host { get; } = host;
        internal bool RideIsCurrent;
        internal bool? VerifiedFailure;
        internal bool Eligible = true;

        internal Seat[] AuthorizedSeats() => [new(configured)];
        internal bool IsAuthorized(CoopSelection selection) => Eligible && selection == configured;
        internal bool HasUniqueSessionBinding(CoopSelection selection) => IsAuthorized(selection);
        internal LocalRoleSettings? ReadRoleSettings(CoopSelection selection) => IsAuthorized(selection) ? new(true, "local") : null;
        internal RoleStatus? ReadRoleStatus(CoopSelection selection) => ReadRoleSettings(selection) is { } settings
            ? new(settings, Host.GameSeats.ReadPresenceRide(selection), RideIsCurrent) : null;
        internal bool HasCompletedHostedRide(CoopSelection selection, Guid command) => command != Guid.Empty &&
            Host.GameSeats.ReadSettledHostedRide(selection, command)?.CompletedOnlineCommand == command;
        internal bool? ReadHostedRideFailure(CoopSelection selection, string account, Guid command, bool refresh) =>
            Host.GameSeats.ReadSettledHostedRide(selection, command) is { } ride && ride.LocalAccountId == account &&
                ride.CompletedOnlineCommand != command ? VerifiedFailure : false;
        internal bool HasFailedHostedRide(CoopSelection selection, string account, Guid command, bool refresh) =>
            ReadHostedRideFailure(selection, account, command, refresh) == true;
    }
}
