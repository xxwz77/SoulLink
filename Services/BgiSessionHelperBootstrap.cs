using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using SoulLink.Relay;

namespace SoulLink.Services;

internal static class BgiSessionHelperBootstrap
{
    internal const string ReceiptPipePrefix = "SoulLink_BgiHelperBootstrap_";
    private const string TaskPrefix = "SoulLink.Dev.BgiHelper.";
    private const string ScheduledBootstrapArgument = "--session-bgi-scheduled-bootstrap-v1";
    private const int TaskCreate = 2, TaskDontAddPrincipalAce = 0x10;
    private const int InteractiveToken = 3, UseSessionId = 4, LeastPrivilege = 0;

    internal static string InstalledHelper =>
        Version.TryParse(BrokerInstall.ReadRequiredAgentVersion(AgentSync.SelfExe), out var version) && version >= new Version(1, 0, 23)
            ? Path.Combine(BrokerInstall.Root, "development-helpers", "bgi-" + version.ToString(3), EngineComponentVersions.AgentFile)
            : "";

    internal static async Task<uint> StartAsync(string helper, BgiSessionLaunch.Bootstrap bootstrap, bool runAsAdmin,
        Func<bool> authorized, CancellationToken ct)
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, ".soullink-dev")) || !Environment.IsPrivilegedProcess ||
            !Guid.TryParseExact(bootstrap.Key, "N", out var key) || bootstrap.Key != key.ToString("N") ||
            bootstrap.RunAsAdmin != runAsAdmin || bootstrap.Session.SessionId == SessionService.CurrentSessionId ||
            string.IsNullOrEmpty(helper) ||
            !string.Equals(helper, InstalledHelper, StringComparison.OrdinalIgnoreCase)) return 0;

        var binding = bootstrap.Session;
        bool Current() => !ct.IsCancellationRequested && authorized() && SessionExplorer.Inspect(binding.SessionId) == binding;
        string taskName = TaskPrefix + bootstrap.Key;
        bool registered = false;
        try
        {
            if (!Current()) return 0;
            using var image = HoldHelper(helper);
            if (image == null) return 0;
            var account = new SecurityIdentifier(binding.OwnerSid).Translate(typeof(NTAccount)).Value;
            using var pipe = SessionExplorer.CreatePipe(ReceiptPipePrefix + bootstrap.Key, binding.OwnerSid);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            DateTime requestedAt = DateTime.UtcNow;
            await Task.Run(() => RegisterAndRun(taskName, helper, bootstrap, account, () => registered = true,
                () => !deadline.IsCancellationRequested && Current()), deadline.Token).ConfigureAwait(false);
            if (!registered || !Current()) return 0;
            await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
            if (!BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint starterPid)) return 0;
            using var starter = OpenPeer(starterPid, helper, binding, requestedAt, isWorker: false, runAsAdmin);
            if (starter == null) return 0;
            uint childPid = await BgiQueuePipe.ReadAsync<uint>(pipe, deadline.Token).ConfigureAwait(false);
            if (childPid == starterPid) return 0;
            using var child = OpenPeer(childPid, helper, binding, requestedAt, isWorker: true, runAsAdmin);
            if (child == null || !Current()) return 0;
            await BgiQueuePipe.WriteAsync(pipe, true, deadline.Token).ConfigureAwait(false);
            return childPid;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or Win32Exception or UnauthorizedAccessException or
            COMException or ArgumentException or InvalidOperationException or SecurityException or IdentityNotMappedException or
            System.Text.Json.JsonException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            if (ex is not OperationCanceledException) App.AppendErrorLog("BgiSessionHelperBootstrap.Start", ex);
            return 0;
        }
        finally
        {
            if (registered) await Task.Run(() => DeleteTask(taskName)).ConfigureAwait(false);
        }
    }

    internal static FileStream? HoldHelper(string path)
    {
        var file = new FileInfo(path);
        string root = BrokerInstall.Root;
        const AccessControlSections aclSections = AccessControlSections.Access | AccessControlSections.Owner;
        for (DirectoryInfo? directory = file.Directory; directory != null; directory = directory.Parent)
        {
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            if ((string.Equals(directory.FullName, root, StringComparison.OrdinalIgnoreCase) ||
                directory.FullName.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) &&
                !AdministratorsControl(directory.GetAccessControl(aclSections))) return null;
        }
        if (!file.Exists || (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return null;
        var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
        bool valid = false;
        try
        {
            valid = AdministratorsControl(stream.GetAccessControl()) &&
                EngineComponentVersions.Read(path, EngineComponentVersions.AgentFile) is { } version &&
                (file.Directory?.Name == "bgi-" + version.ToString(3) ||
                 string.Equals(file.Directory?.FullName, root, StringComparison.OrdinalIgnoreCase));
            return valid ? stream : null;
        }
        finally { if (!valid) stream.Dispose(); }
    }

    private static bool AdministratorsControl(FileSystemSecurity security)
    {
        static bool Trusted(SecurityIdentifier sid) => sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);

        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !Trusted(owner)) return false;
        const FileSystemRights updates = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes |
            FileSystemRights.WriteExtendedAttributes | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.Delete |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        const uint genericWriteOrAll = 0x50000000;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                ((uint)rule.FileSystemRights & ((uint)updates | genericWriteOrAll)) != 0 &&
                !Trusted((SecurityIdentifier)rule.IdentityReference)) return false;
        return true;
    }

    internal static SafeProcessHandle? OpenPeer(uint pid, string helper, SessionExplorer.Binding binding, DateTime requestedAt,
        bool isWorker, bool runAsAdmin)
        => OpenPeer(pid, helper, binding, requestedAt, isWorker, runAsAdmin, out _);

    internal enum PeerRejection { None, Process, StartTime, Image, Identity, Exited }

    internal static SafeProcessHandle? OpenPeer(uint pid, string helper, SessionExplorer.Binding binding, DateTime requestedAt,
        bool isWorker, bool runAsAdmin, out PeerRejection rejection)
    {
        rejection = PeerRejection.Process;
        if (pid == 0 || pid > int.MaxValue) return null;
        const uint queryLimitedInformation = 0x1000, stillActive = 259;
        var process = OpenProcess(queryLimitedInformation, false, pid);
        try
        {
            if (process.IsInvalid || !GetProcessTimes(process, out long created, out _, out _, out _)) return null;

            rejection = PeerRejection.StartTime;
            if (created < requestedAt.ToFileTimeUtc()) return null;

            rejection = PeerRejection.Image;
            if (!BrokerProgramProtocol.MatchesProtectedImage(process, helper)) return null;

            rejection = PeerRejection.Identity;
            var owner = BrokerSecurity.InspectProcess((int)pid);
            if (owner.SessionId != binding.SessionId || owner.Sid != binding.OwnerSid || owner.Sid == BrokerSecurity.SystemSid)
                return null;
            if (isWorker && (owner.Elevated || owner.Administrator) &&
                !(runAsAdmin && BgiSessionLaunch.MatchesFullAdministratorProcess(pid, binding))) return null;

            rejection = PeerRejection.Exited;
            if (!GetExitCodeProcess(process, out uint exit) || exit != stillActive) return null;

            rejection = PeerRejection.None;
            return process;
        }
        finally { if (rejection != PeerRejection.None) process.Dispose(); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);

    private static object Scheduler()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Task Scheduler unavailable.");
        dynamic scheduler = Activator.CreateInstance(type) ?? throw new InvalidOperationException("Task Scheduler unavailable.");
        scheduler.Connect();
        return scheduler;
    }

    private static void RegisterAndRun(string taskName, string helper, BgiSessionLaunch.Bootstrap bootstrap, string account,
        Action registered, Func<bool> authorized)
        => RegisterDesktopTask(taskName, helper,
            FormattableString.Invariant($"{ScheduledBootstrapArgument} {bootstrap.Key} {Environment.ProcessId} {(bootstrap.RunAsAdmin ? 1 : 0)}"),
            bootstrap.Session.SessionId, account, registered, authorized, "PT15S");

    internal static void RegisterDesktopTask(string taskName, string helper, string helperArguments, int sessionId,
        string account, Action registered, Func<bool> authorized, string timeLimit)
    {
        dynamic scheduler = Scheduler();
        dynamic root = scheduler.GetFolder("\\");
        dynamic definition = scheduler.NewTask(0);
        definition.Principal.UserId = account;
        definition.Principal.LogonType = InteractiveToken;
        definition.Principal.RunLevel = LeastPrivilege;
        definition.Settings.AllowDemandStart = true;
        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.StopIfGoingOnBatteries = false;
        definition.Settings.ExecutionTimeLimit = timeLimit;
        dynamic action = definition.Actions.Create(0);
        action.Path = helper;
        action.WorkingDirectory = Path.GetDirectoryName(helper)!;
        action.Arguments = helperArguments;
        if (!authorized()) return;

        // The account can execute the fixed action using its existing interactive token. Only administrators and
        // the scheduler can alter the task, and a created task has no triggers or executable arguments from the action.
        dynamic task = root.RegisterTaskDefinition(taskName, definition, TaskCreate | TaskDontAddPrincipalAce,
            account, null, InteractiveToken, "D:P(A;;FA;;;SY)(A;;FA;;;BA)");
        registered();
        if (!authorized()) return;
        _ = task.RunEx(null, UseSessionId, sessionId, account);
    }

    internal static void DeleteTask(string taskName)
    {
        try
        {
            dynamic scheduler = Scheduler();
            dynamic root = scheduler.GetFolder("\\");
            root.DeleteTask(taskName, 0);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or
            Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            App.AppendErrorLog("BgiSessionHelperBootstrap.Cleanup", ex);
        }
    }
}
