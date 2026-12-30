using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Plugins;
using SharedDispatch = System.Func<string, System.Func<bool>,
    System.Func<System.IO.Stream, int, string, System.Threading.CancellationToken, System.Threading.Tasks.Task>,
    System.Threading.CancellationToken, System.Threading.Tasks.Task>;

namespace SoulLink.Services;

// Created only after the catalog binding, whole bundle and author proof were verified.
// All runtime files come from the same open archive. Never resolve a worker via PATH.
internal sealed class VerifiedSessionWorker : IDesktopSessionWorker, IServiceProvider, IDisposable
{
    private const string Entry = CommunityModulePackage.WorkerEntry;
    private readonly string directory;
    private readonly List<FileStream> pins = [];
    private readonly IDesktopWorkerModule module;
    private readonly CancellationTokenSource stop = new();
    private readonly SharedModuleProcess? coordinator;
    public bool ExperimentalEnabled => ExperimentalModule.Enabled;

    internal VerifiedSessionWorker(IDesktopWorkerModule owner, byte[] signedBundle)
    {
        module = owner;
        using var zip = new ZipArchive(new MemoryStream(signedBundle, false));
        if (!CommunityModulePackage.ValidWorkerArchive(zip)) throw new InvalidDataException("工作进程包布局无效。");
        // Program Files is readable across logons. Deny write access to ordinary session users.
        directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "SoulLink-Worker-" + Guid.NewGuid().ToString("N"));
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        foreach (var id in new[]{ WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinUsersSid })
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(id, null),
                id == WellKnownSidType.BuiltinUsersSid ? FileSystemRights.ReadAndExecute : FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(directory).Create(acl);
        try
        {
            foreach (var entry in zip.Entries.Where(x => x.FullName.StartsWith("worker/", StringComparison.Ordinal)))
            {
                string path = Path.Combine(directory, entry.FullName[7..]);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var input = entry.Open();
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] buffer = new byte[65536];
                    for (long left = entry.Length; left > 0;)
                    {
                        int n = input.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
                        if (n == 0) throw new EndOfStreamException();
                        digest.AppendData(buffer, 0, n);
                        output.Write(buffer, 0, n);
                        left -= n;
                    }
                    if (input.ReadByte() != -1) throw new InvalidDataException();
                }
                var pin = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                pins.Add(pin);
                if (!CryptographicOperations.FixedTimeEquals(digest.GetHashAndReset(), SHA256.HashData(pin)))
                    throw new InvalidDataException("工作进程文件与签名包不符。");
            }
            // Only offer the optional service when the entire entry point came from the pinned archive.
            if (SharedModuleProcess.HasEntry(zip))
                coordinator = new SharedModuleProcess(directory, module.Id);
        }
        catch { Dispose(); throw; }
    }

    public object? GetService(Type type) => type == typeof(SharedDispatch) && coordinator != null
        ? (SharedDispatch)RunSharedAsync : null;

    public Task RunAsync(string accountId, Func<bool> authorized,
        Func<Stream, CancellationToken, Task> communicate, CancellationToken ct)
        => RunVerifiedAsync(accountId, authorized, (pipe, _, _, _, token) => communicate(pipe, token), ct);

    private Task RunSharedAsync(string accountId, Func<bool> authorized,
        Func<Stream, int, string, CancellationToken, Task> communicate, CancellationToken ct)
        => RunVerifiedAsync(accountId, authorized, (pipe, pid, session, sid, token) =>
            coordinator!.RunAsync(pid, session, sid, (central, endpoint) => communicate(pipe, central, endpoint, token), token), ct);

    private async Task RunVerifiedAsync(string accountId, Func<bool> authorized,
        Func<Stream, int, int, string, CancellationToken, Task> communicate, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token, ModuleMessaging.AccountLifetime);
        var cfg = App.Config;
        var account = cfg.Accounts.SingleOrDefault(a => a.Id == accountId);
        bool Allowed() => !lifetime.IsCancellationRequested && ReferenceEquals(cfg, App.Config) &&
            ReferenceEquals(DesktopPlugins.GetActive(module.Id), module) && account != null &&
            AccountScope.UsesLocalDelivery(account) && AccountScope.IsAllowed(account, cfg) && authorized();
        if (account == null || !Allowed()) throw new UnauthorizedAccessException();
        var session = SessionService.Find(await SessionService.QueryAsync().ConfigureAwait(false), account.UserName);
        if (session == null || account.SessionId > 0 && account.SessionId != session.Id ||
            FlowRunner.BindLocalSession(accountId, session.Id, cfg, Allowed, out var sid) is not { } owns || !owns())
            throw new InvalidOperationException("目标账号的登录会话不可用。");
        using var watch = TickHub.RegisterBackground("模块工作进程会话", 1, () =>
        {
            try { if (owns()) return; }
            catch (Exception) { /* authorization unavailable */ }
            try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        });
        using var me = WindowsIdentity.GetCurrent();
        var acl = new PipeSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new PipeAccessRule(me.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(sid), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        string endpoint = "SoulLinkWorker-" + Guid.NewGuid().ToString("N");
        using var pipe = NamedPipeServerStreamAcl.Create(endpoint, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, acl);
        var exe = Path.Combine(directory, Entry[7..]);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        startup.CancelAfter(TimeSpan.FromSeconds(35));
        var bootstrap = new SessionWorkerBootstrap();
        var result = await SystemLauncher.LaunchSessionWorkerAsync(session.Id, sid, AccountScope.IsPrimaryUser(account, cfg),
            directory, endpoint, startup.Token, owns, bootstrap).ConfigureAwait(false);
        if (!result.Ok || result.Pid <= 0)
        {
            ApplicationLog.Write("app", $"module={module.Id} session={session.Id} worker=launch-failed {bootstrap.Diagnostic}");
            // Keep the original exception contract for installed modules.
            var failure = new InvalidOperationException("目标会话未确认工作进程启动。");
            failure.Data["SoulLink.SessionWorker.Stage"] = bootstrap.Stage;
            failure.Data["SoulLink.SessionWorker.UserMessage"] = bootstrap.Hint;
            throw failure;
        }
        using var peer = BgiProcessProbe.TryOpenLive(result.Pid) ?? throw new InvalidOperationException("工作进程已退出。");
        await pipe.WaitForConnectionAsync(startup.Token).ConfigureAwait(false);
        var identity = BrokerSecurity.InspectProcess(result.Pid);
        if (!BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) || pid != result.Pid ||
            identity.SessionId != session.Id || identity.Sid != sid || !identity.Elevated || !identity.Administrator ||
            !string.Equals(BgiProcessProbe.ReadImage(peer), exe, StringComparison.OrdinalIgnoreCase) ||
            !BgiProcessProbe.MatchesLiveSession(peer, result.Pid, session.Id, 0) || !owns())
            throw new UnauthorizedAccessException("工作进程身份不匹配。");
        using var cancel = lifetime.Token.Register(pipe.Dispose);
        try
        {
            ApplicationLog.Write("app", $"module={module.Id} session={session.Id} worker=connected");
            await communicate(pipe, result.Pid, session.Id, sid, lifetime.Token).ConfigureAwait(false);
        }
        finally
        {
            pipe.Dispose();
            // The worker observes EOF, cancels its task and releases keys before exit.
            for (int i = 0; i < 60 && !BgiProcessProbe.Exited(peer); i++)
                await Task.Delay(50).ConfigureAwait(false);
            ApplicationLog.Write("app", $"module={module.Id} session={session.Id} worker=disconnected");
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        foreach (var file in pins) file.Dispose();
        pins.Clear();
        stop.Dispose();
        try { Directory.Delete(directory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { ApplicationLog.Write("app", $"module={module.Id} cleanup={ex.GetType().Name}"); }
    }
}
