namespace SoulLink.Models
{
    public sealed class AppConfig
    {
        public BgiSettings Settings { get; } = new();
        public List<Account> Accounts { get; } = new();
    }

    public sealed record Account(string UserName);
    public sealed record FlowBgiRunReceipt(string Exe, string TaskName, bool OneDragon, int Pid,
        DateTime ProcessStartUtc, DateTime LogDay, long LogOffset, string LogIdentity, string LogFingerprint)
    {
        public string? CompletionGroup { get; init; }
    }
    public sealed record SessionInfo(int Id);
    public sealed record BgiAfterUpdateAction(bool StartsTask = false);

    public sealed class BgiSettings
    {
        public Dictionary<string, string> BgiPaths { get; } = new();
        public Dictionary<string, List<string>> BgiKnownPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> BgiPinnedUsers { get; } = new();
        public Dictionary<string, BgiAfterUpdateAction> BgiActions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool BgiMigrated { get; set; }

        public BgiAfterUpdateAction GetBgiUpdateAction(string user, string path) =>
            BgiActions.GetValueOrDefault(user) ?? new();

        public void SetBgiUpdateAction(string user, BgiAfterUpdateAction action)
        {
            if (action.StartsTask) BgiActions[user] = action;
            else BgiActions.Remove(user);
        }
    }
}

namespace SoulLink.Services
{
    using SoulLink.Models;

    internal static class App
    {
        internal static AppConfig Config { get; } = new();
    }

    internal static class ConfigStore
    {
        internal static void Save(AppConfig cfg) { }
    }

    internal static class AccountScope
    {
        internal static List<Account> Accounts(AppConfig cfg) => cfg.Accounts;
    }

    internal static class AccountStateCenter
    {
        internal sealed record Snapshot(bool HasSession, bool BgiRunning, int SessionId, string BgiPath);
        internal static DateTime LastRefresh => DateTime.MinValue;
        internal static List<SessionInfo> Sessions { get; } = new();
        internal static Snapshot? GetByUser(string user) => null;
        internal static void MarkConfigurationDirty() { }
    }

    internal static class SessionService
    {
        internal static Task<List<SessionInfo>> QueryAsync() => Task.FromResult(new List<SessionInfo>());
        internal static SessionInfo? Find(List<SessionInfo> sessions, string user) => null;
        internal static string BareName(string user) => user[(user.LastIndexOf('\\') + 1)..];
    }

    public static class BgiLogWatcher
    {
        public sealed record Instance(int SessionId, DateTime StartTime, string ExePath);
        internal static Dictionary<int, Instance> Discover() => new();
        internal static List<Instance> DiscoverAll() => new();
    }
}
