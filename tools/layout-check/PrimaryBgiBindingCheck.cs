extern alias DesktopBinary;

using System.IO;
using System.Reflection;
using SoulLink.Models;
using SoulLink.Services;
using Desktop = DesktopBinary::SoulLink.App;
using DesktopConfig = DesktopBinary::SoulLink.Services.ConfigStore;
using DesktopPaths = DesktopBinary::SoulLink.Services.BgiPathResolver;

string originalPath = Environment.GetEnvironmentVariable("SOULLINK_CONFIG") ?? "";
string? originalData = Environment.GetEnvironmentVariable("SOULLINK_DATA_DIR");
string temporary = Directory.CreateTempSubdirectory("SoulLink-PrimaryBgiBinding-").FullName;
string configFile = Path.Combine(temporary, "config.json");
Environment.SetEnvironmentVariable("SOULLINK_CONFIG", configFile);
Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", Path.Combine(temporary, "data"));
ApplicationLog.Configure(temporary);

try
{
    string executable = Path.Combine(temporary, "installation-1", "BetterGI.exe");
    string replacement = Path.Combine(temporary, "installation-2", "BetterGI.exe");
    string wrongName = Path.Combine(temporary, "Wrong.exe");
    foreach (var path in new[] { executable, replacement, wrongName })
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "inert test placeholder");
    }

    // Exercise the deployed binary's row and invalid-input paths without populating a real user's binding.
    var assemblyRows = DesktopBridge.Method<Func<AppConfig, List<Account>>>("SoulLink.Services.PrimaryBgiBinding", "Rows");
    var assemblyValidate = DesktopBridge.Method<Action<AppConfig, Account, string?>>("SoulLink.Services.PrimaryBgiBinding", "Validate");
    var assemblyBind = DesktopBridge.Method<Action<Account, string>>("SoulLink.Services.PrimaryBgiBinding", "Bind");
    var empty = DesktopConfig.Defaults();
    DesktopBridge.SetConfig(empty);
    var assemblyRow = assemblyRows(empty).Single();
    Check(empty.Accounts.Count == 0 && assemblyRow.DisplayName == "主会话", "compiled binary renders main row on an empty install");
    Reject<InvalidDataException>(() => assemblyValidate(empty, assemblyRow, wrongName), "compiled binary rejects a different executable");
    Reject<InvalidDataException>(() => assemblyBind(assemblyRow, wrongName), "compiled binary validates before opening a Windows session");
    Check(!File.Exists(configFile), "compiled negative path does not write a configuration");
    empty.Settings.OnlyAutomationAccounts = true;
    Check(assemblyRows(empty).Count == 0, "compiled binary hides main row when only automation accounts are enabled");

    // Keep the native identity boundary synthetic. Paths, atomic config I/O and data invalidation are the binary's real implementations.
    var config = DesktopConfig.Defaults();
    DesktopBridge.SetConfig(config);
    var row = PrimaryBgiBinding.Rows(config).Single();
    var stale = PrimaryBgiBinding.Rows(config).Single();
    Check(config.Accounts.Count == 0 && !File.Exists(configFile) && row.UserName == SessionService.CurrentUser,
        "without an RDP account, viewing settings does not persist the synthetic row");
    Reject<InvalidDataException>(() => PrimaryBgiBinding.Bind(row, Path.Combine(temporary, "missing", "BetterGI.exe")), "missing file cannot bind");
    Reject<InvalidDataException>(() => PrimaryBgiBinding.Bind(row, wrongName), "wrong file name cannot bind");
    QuickActionPlan.ConsoleAvailable = false;
    Reject<InvalidOperationException>(() => PrimaryBgiBinding.Bind(row, executable), "missing physical console denies binding");
    QuickActionPlan.ConsoleAvailable = true;
    QuickActionPlan.ConfiguredSidMatches = false;
    Reject<InvalidOperationException>(() => PrimaryBgiBinding.Bind(row, executable), "mismatched Windows account SID denies binding");
    QuickActionPlan.ConfiguredSidMatches = true;
    Check(config.Accounts.Count == 0 && !File.Exists(configFile), "rejected binds did not persist a row");

    // Make the config directory unwritable as a directory without touching filesystem permissions.
    string blockedParent = Path.Combine(temporary, "blocked");
    File.WriteAllText(blockedParent, "path component is already a file");
    Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(blockedParent, "config.json"));
    Reject<IOException>(() => PrimaryBgiBinding.Bind(row, executable), "failed save is surfaced");
    Environment.SetEnvironmentVariable("SOULLINK_CONFIG", configFile);
    Check(config.Accounts.Count == 0 && config.Settings.BgiPaths.Count == 0 &&
        config.Settings.BgiPinnedUsers.Count == 0 && config.Settings.BgiKnownPaths.Count == 0,
        "failed first save rolls back account, path, pin and path history");

    var lan = new Account { Id = "same-name-lan", UserName = row.UserName, DisplayName = "另一台电脑", LanAgentBinding = new string('A', 64) };
    config.Accounts.Add(lan);
    var remote = new Account { Id = "same-name-remote", UserName = row.UserName, RdpHost = "fixture.invalid" };
    config.Accounts.Add(remote);
    var displayed = PrimaryBgiBinding.Rows(config);
    Check(displayed.Count(account => AccountScope.IsPrimaryUser(account, config)) == 1 &&
        !displayed.Contains(lan) && !displayed.Contains(remote), "same-name remote accounts cannot read or edit the local target's path");
    Reject<InvalidOperationException>(() => PrimaryBgiBinding.Bind(lan, executable), "paired LAN row cannot use main binding entry");
    Reject<InvalidOperationException>(() => PrimaryBgiBinding.Bind(remote, executable), "unpaired remote row cannot use main binding entry");
    config.Accounts.Remove(remote);

    var other = new Account { Id = "other-local", UserName = "moss-fixture", DisplayName = "苔原" };
    config.Accounts.Add(other);
    config.Settings.BgiPaths[other.UserName] = executable;
    Reject<InvalidOperationException>(() => PrimaryBgiBinding.Bind(row, executable), "another account's installation cannot be shared");
    config.Settings.BgiPaths.Remove(other.UserName);

    PrimaryBgiBinding.Bind(row, executable);
    Check(config.Accounts.Count == 3 && config.Accounts.Contains(row) &&
        DesktopPaths.IsPinned(row.UserName) && DesktopPaths.GetBoundPath(row.UserName) == executable,
        "bind adds one ordinary local account and persists the selected installation");
    Check(lan.LanAgentBinding?.Length == 64 && row.SessionId <= 0 && string.IsNullOrEmpty(row.RdpHost),
        "bind requires no saved RDP host, session or change to LAN pairing");
    Reject<InvalidOperationException>(() => PrimaryBgiBinding.Bind(stale, replacement), "stale placeholder cannot create a second record");
    Check(ReferenceEquals(PrimaryBgiBinding.Rows(config).First(), row), "opening settings reuses the persisted account object");

    string key = row.UserName.ToUpperInvariant();
    var update = new BgiAfterUpdateAction { ExePath = executable, Mode = BgiAfterUpdateMode.ResumeOriginal };
    config.Settings.BgiUpdateActions[key] = update;
    ConfigStore.SaveConfirmed(config);
    string saved = File.ReadAllText(configFile);
    Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(blockedParent, "config.json"));
    Reject<IOException>(() => PrimaryBgiBinding.Bind(row, replacement), "failed replacement save is surfaced");
    Environment.SetEnvironmentVariable("SOULLINK_CONFIG", configFile);
    Check(DesktopPaths.GetBoundPath(row.UserName) == executable &&
        config.Settings.BgiKnownPaths[row.UserName].SequenceEqual([executable]) &&
        config.Settings.BgiUpdateActions[key] == update &&
        File.ReadAllText(configFile) == saved, "failed replacement preserves in-memory and durable binding");

    config = DesktopConfig.Load();
    DesktopBridge.SetConfig(config);
    var reloaded = PrimaryBgiBinding.Rows(config).First();
    Check(reloaded.Id == row.Id && DesktopPaths.GetBoundPath(reloaded.UserName) == executable,
        "reload restores the same ordinary ID and BGI binding");
    reloaded.DisplayName = "观星者";
    PrimaryBgiBinding.Bind(reloaded, replacement);
    Check(PrimaryBgiBinding.Rows(config).First().DisplayName == "观星者" &&
        config.Accounts.Count == 3 && DesktopPaths.GetBoundPath(reloaded.UserName) == replacement,
        "changing the path keeps custom display name and existing account");

    config.Settings.OnlyAutomationAccounts = true;
    Check(!PrimaryBgiBinding.Rows(config).Contains(reloaded), "only automation mode hides the existing local main account");
    Reject<InvalidOperationException>(() => PrimaryBgiBinding.Clear(reloaded, reloaded.Id, reloaded.UserName),
        "mode change rejects stale unbind entry");
    Reject<InvalidOperationException>(() => PrimaryBgiBinding.Bind(reloaded, executable), "mode change rejects stale bind entry");
    config.Settings.OnlyAutomationAccounts = false;
    var duplicate = new Account { UserName = reloaded.UserName, Id = "duplicate-main" };
    config.Accounts.Add(duplicate);
    Reject<InvalidOperationException>(() => PrimaryBgiBinding.Bind(reloaded, executable), "duplicate local main accounts require correction");
    config.Accounts.Remove(duplicate);

    var duplicateId = new Account { UserName = "maple-fixture", Id = reloaded.Id };
    config.Accounts.Add(duplicateId);
    Reject<InvalidOperationException>(() => PrimaryBgiBinding.Bind(reloaded, executable),
        "a different user sharing the ID cannot leave a binding with no usable action target");
    Reject<InvalidOperationException>(() => PrimaryBgiBinding.Clear(reloaded, reloaded.Id, reloaded.UserName),
        "duplicate account ID also blocks clearing");
    config.Accounts.Remove(duplicateId);

    string reloadedId = reloaded.Id;
    string reloadedUser = reloaded.UserName;
    Reject<InvalidOperationException>(() => PrimaryBgiBinding.Clear(row, row.Id, row.UserName),
        "button from a previous configuration cannot clear a replacement row with the same ID and login");
    reloaded.UserName = "ash-fixture";
    Reject<InvalidOperationException>(() => PrimaryBgiBinding.Clear(reloaded, reloadedId, reloadedUser),
        "button cannot clear a row renamed after rendering");
    reloaded.UserName = reloadedUser;
    reloaded.Id = "different-account-id";
    Reject<InvalidOperationException>(() => PrimaryBgiBinding.Clear(reloaded, reloadedId, reloadedUser),
        "button cannot clear a row whose account ID changed after rendering");
    reloaded.Id = reloadedId;
    Check(DesktopPaths.GetBoundPath(reloaded.UserName) == replacement,
        "rejected clear actions preserve the active binding");
    Check(PrimaryBgiBinding.Clear(reloaded, reloaded.Id, reloaded.UserName) &&
        !PrimaryBgiBinding.Clear(reloaded, reloaded.Id, reloaded.UserName),
        "clear succeeds once for the current bound row");
    var cleared = DesktopConfig.Load();
    DesktopBridge.SetConfig(cleared);
    Check(PrimaryBgiBinding.Rows(cleared).First().Id == row.Id &&
        !DesktopPaths.IsPinned(reloaded.UserName) && DesktopPaths.GetBoundPath(reloaded.UserName).Length == 0,
        "clear persists removal of the BGI binding and keeps the account ID");
    Console.WriteLine("PASS: compiled desktop entry and isolated main BGI binding, save, reload, rollback and clear.");
}
finally
{
    DesktopConfig.Flush();
    DesktopBridge.Method<Action>("SoulLink.Services.ApplicationLog", "Flush")();
    Environment.SetEnvironmentVariable("SOULLINK_CONFIG", originalPath);
    Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", originalData);
    Directory.Delete(temporary, recursive: true);
}

static void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
}

static void Reject<T>(Action operation, string description) where T : Exception
{
    try { operation(); }
    catch (T) { return; }
    throw new InvalidOperationException(description);
}

static class DesktopBridge
{
    internal static void SetConfig(AppConfig config)
        => typeof(Desktop).GetProperty(nameof(Desktop.Config))!.GetSetMethod(nonPublic: true)!.Invoke(null, [config]);

    internal static T Method<T>(string type, string name) where T : Delegate
        => typeof(Desktop).Assembly.GetType(type, throwOnError: true)!
            .GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .CreateDelegate<T>();
}

namespace SoulLink.Services
{
    internal static class App
    {
        internal static AppConfig Config => Desktop.Config;
    }

    internal static class ConfigStore
    {
        internal static readonly Action<AppConfig> SaveConfirmed =
            DesktopBridge.Method<Action<AppConfig>>("SoulLink.Services.ConfigStore", "SaveConfirmed");
    }

    internal static class SessionService
    {
        internal const string CurrentUser = "cedar-fixture";
        internal static string BareName(string user) => user[(user.LastIndexOf('\\') + 1)..];
    }

    internal static class RdpSessionOperation
    {
        internal static readonly Func<string?, bool, bool> UsesLocalSession =
            DesktopBridge.Method<Func<string?, bool, bool>>("SoulLink.Services.RdpSessionOperation", "UsesLocalSession");
    }

    internal static class QuickActionPlan
    {
        internal const string PrimaryId = DesktopBinary::SoulLink.Services.QuickActionPlan.PrimaryId;
        internal sealed record PrimarySession(string User);
        internal static bool ConsoleAvailable = true;
        internal static bool ConfiguredSidMatches = true;
        internal static PrimarySession? ResolveCurrentPrimarySession() => ConsoleAvailable ? new(SessionService.CurrentUser) : null;
        internal static bool CanUseCurrentPrimarySession(Account account, PrimarySession session)
            => ConfiguredSidMatches && account.UserName == session.User;
    }

    internal static class BgiPathResolver
    {
        internal static readonly Func<string, string, bool> HasSharedBoundDirectory =
            DesktopBridge.Method<Func<string, string, bool>>("SoulLink.Services.BgiPathResolver", "HasSharedBoundDirectory");
        internal static void Pin(string user, string path) => DesktopPaths.Pin(user, path);
        internal static bool IsPinned(string user) => DesktopPaths.IsPinned(user);
        internal static void InvalidateCache(string user) => DesktopPaths.InvalidateCache(user);
    }

    internal static class BgiDataCenter
    {
        internal static readonly Action<string> ClearPath =
            DesktopBridge.Method<Action<string>>("SoulLink.Services.BgiDataCenter", "ClearPath");
        internal static void Invalidate(string user) => DesktopBinary::SoulLink.Services.BgiDataCenter.Invalidate(user);
    }
}

namespace SoulLink.Relay
{
    internal static class BgiSessionLaunch
    {
        internal delegate bool TryPath(string? path, out string exe);
        internal static readonly TryPath TryExecutable =
            DesktopBridge.Method<TryPath>("SoulLink.Relay.BgiSessionLaunch", "TryExecutable");
    }
}
