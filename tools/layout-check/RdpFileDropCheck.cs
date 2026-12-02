using SoulLink.Relay;
using SoulLink.Services;
using System.Security.Principal;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;

if (args is ["--approval-only"])
{
    await CheckApprovalAsync();
    return;
}

try
{
    if (args.Length == 2 && args[0] == "--portal-helper-denied")
        RdpFileDropNativeCheck.Run(args[1], expectAccessDenied: true);
    else if (args.Length == 2 && args[0] == "--session-explorer-agent")
        RdpFileDropNativeCheck.Run(null, explorerAgent: args[1]);
    else if (!args.Contains("--transfer-only"))
        RdpFileDropNativeCheck.Run(args.Length == 2 && args[0] == "--portal-helper" ? args[1] : null);
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    Environment.ExitCode = 1;
    return;
}
using (var portal = new MemoryStream())
{
    await RdpFileDropPortalWire.WriteStartupAsync(portal, RdpFileDropPortalStatus.Ready);
    await RdpFileDropPortalWire.WriteAsync(portal, new RdpFileDropPortalRequest(1024, -21, 402,
        [@"C:\isolated\文件.txt", @"C:\isolated\folder"]));
    portal.Position = 0;
    Check(await RdpFileDropPortalWire.ReadStartupAsync(portal, CancellationToken.None) == RdpFileDropPortalStatus.Ready,
        "portal startup handshake");
    var request = await RdpFileDropPortalWire.ReadAsync(portal, CancellationToken.None);
    Check(request is { Window: 1024, X: -21, Y: 402 } && request.Paths.SequenceEqual(
        new[] { @"C:\isolated\文件.txt", @"C:\isolated\folder" }), "portal preserves coordinates and Explorer file names");
    Check(await RdpFileDropPortalWire.ReadAsync(portal, CancellationToken.None) == null, "portal stop on owner closing");
}
using (var oldPortal = new MemoryStream())
{
    await RdpFileDropPortalWire.WriteAsync(oldPortal, new RdpFileDropPortalRequest(0, 0, 0, []));
    oldPortal.Position = 0;
    await Reject(() => RdpFileDropPortalWire.ReadStartupAsync(oldPortal, CancellationToken.None),
        "legacy helper without startup confirmation");
}

string scratch = Directory.CreateTempSubdirectory("SoulLinkDropCheck-").FullName;
try
{
    string source = Directory.CreateDirectory(Path.Combine(scratch, "source")).FullName;
    string destination = Directory.CreateDirectory(Path.Combine(scratch, "destination")).FullName;
    string folder = Directory.CreateDirectory(Path.Combine(source, "示例")).FullName;
    Directory.CreateDirectory(Path.Combine(folder, "empty"));
    byte[] bytes = new byte[RdpFileDropProtocol.BufferSize + 17];
    new Random(123).NextBytes(bytes);
    File.WriteAllBytes(Path.Combine(folder, "数据.txt"), bytes);
    string topFile = Path.Combine(source, "top.txt");
    File.WriteAllText(topFile, "top-level file");

    using var copy = new MemoryStream();
    await RdpFileDropTransfer.SendAsync(copy, [folder, topFile], CancellationToken.None);
    await BgiQueuePipe.WriteAsync(copy, new RdpFileDropProtocol.Frame("finish"), CancellationToken.None);
    copy.Position = 0;
    await RdpFileDropReceiver.StoreAsync(copy, destination, CancellationToken.None);
    Check(File.ReadAllBytes(Path.Combine(destination, "示例", "数据.txt")).SequenceEqual(bytes), "file payload");
    Check(Directory.Exists(Path.Combine(destination, "示例", "empty")), "empty folder");
    Check(File.ReadAllText(Path.Combine(destination, "top.txt")) == "top-level file", "multiple roots");

    copy.Position = 0;
    await Reject(() => RdpFileDropReceiver.StoreAsync(copy, destination, CancellationToken.None), "existing roots");
    Check(File.ReadAllText(Path.Combine(destination, "top.txt")) == "top-level file", "existing data unchanged");

    foreach (string invalid in new[] { "..", "..\\outside", "C:other", "name:stream", "LPT¹.txt", "CON.txt", "trailing." })
    {
        using var input = await MakeInput(new RdpFileDropProtocol.Frame("file", invalid));
        await Reject(() => RdpFileDropReceiver.StoreAsync(input, destination, CancellationToken.None), invalid);
    }
    using (var input = await MakeInput(new RdpFileDropProtocol.Frame("file", "short.bin", 20)))
    {
        await Reject(() => RdpFileDropReceiver.StoreAsync(input, destination, CancellationToken.None), "short data");
        Check(!File.Exists(Path.Combine(destination, "short.bin")), "short data never published");
    }
    using (var input = await MakeInput(new RdpFileDropProtocol.Frame("file", "big.bin", long.MaxValue)))
        await Reject(() => RdpFileDropReceiver.StoreAsync(input, destination, CancellationToken.None), "maximum size");
    using (var input = await MakeInput(new RdpFileDropProtocol.Frame("file", "duplicate.bin"),
        new RdpFileDropProtocol.Frame("file", "DUPLICATE.bin")))
        await Reject(() => RdpFileDropReceiver.StoreAsync(input, destination, CancellationToken.None), "case-insensitive duplicate");
    Check(!Directory.EnumerateFileSystemEntries(destination, ".SoulLinkDrop-*").Any(), "staging cleanup");

    string junction = Path.Combine(scratch, "junction");
    using var createJunction = Process.Start(new ProcessStartInfo("cmd.exe")
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        ArgumentList = { "/c", "mklink", "/J", junction, folder }
    }) ?? throw new InvalidOperationException("cannot create reparse fixture");
    await createJunction.WaitForExitAsync();
    Check(createJunction.ExitCode == 0, "reparse fixture");
    using var blocked = new MemoryStream();
    await Reject(() => RdpFileDropTransfer.SendAsync(blocked, [junction], CancellationToken.None), "source junction");
    await Reject(() => RdpFileDropTransfer.SendAsync(blocked, [Path.Combine(junction, "数据.txt")], CancellationToken.None),
        "junction in a source ancestor");
    using (var input = await MakeInput(new RdpFileDropProtocol.Frame("file", "wrong.txt"),
        new RdpFileDropProtocol.Frame("finish")))
        await Reject(() => RdpFileDropReceiver.StoreAsync(input, junction, CancellationToken.None), "destination junction");
    Check(blocked.Length == 0 && !File.Exists(Path.Combine(folder, "wrong.txt")), "reparse paths untouched");
    SessionExplorerCheck.Run(scratch);

    if (args.Contains("--desktop-token"))
    {
        using var current = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        using var token = RdpFileDropProtocol.OpenDesktopToken(current.User!, process.SessionId);
        await WindowsIdentity.RunImpersonatedAsync(token, async () =>
        {
            await Task.Yield();
            using var ordinary = WindowsIdentity.GetCurrent(ifImpersonating: true);
            Check(current.User == ordinary?.User, "interactive identity survives across awaits");
            Check(ordinary != null && !new WindowsPrincipal(ordinary).IsInRole(WindowsBuiltInRole.Administrator),
                "impersonation excludes administrator membership");
        });
    }
    await CheckApprovalAsync();
    Console.WriteLine("RDP file drop checks passed");
}
finally
{
    Directory.Delete(scratch, recursive: true);
}

static async Task CheckApprovalAsync()
{
    using var caller = WindowsIdentity.GetCurrent();
    using var ordinary = RdpFileDropProtocol.CreateOrdinaryToken(caller.AccessToken, restrictCallerDirectly: true);
    using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var ct = lifetime.Token;
    await CheckReadWritePipeAsync(caller.User!, ordinary, ct);

    string scratch = Directory.CreateTempSubdirectory("SoulLinkDropApproval-").FullName;
    try
    {
        string original = Directory.CreateDirectory(Path.Combine(scratch, "确认目录")).FullName;
        string other = Directory.CreateDirectory(Path.Combine(scratch, "其他目录")).FullName;
        string source = Path.Combine(scratch, "复制项.txt");
        File.WriteAllText(source, "synthetic only");

        await ExchangeAsync(async (host, receiving) =>
        {
            string proposed = await RdpFileDropTransfer.ReadDestinationAsync(host, ct);
            var choice = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var approving = RdpFileDropTransfer.ApproveDestinationAsync(host, proposed, (path, _) =>
            {
                Check(path == original, "the dialog reads the exact approved directory");
                return choice.Task;
            }, () => true, ct);
            Check(!approving.IsCompleted && !receiving.IsCompleted && !Directory.EnumerateFileSystemEntries(original).Any(),
                "no staging or file data before confirmation");
            try { Directory.Move(original, original + "-replaced"); throw new InvalidOperationException("Pending directory could be replaced"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            choice.SetResult(true);
            Check(await approving, "approved metadata unlocks host upload");
            await WindowsIdentity.RunImpersonatedAsync(ordinary, () => RdpFileDropTransfer.SendAsync(host, [source], ct));
            await BgiQueuePipe.WriteAsync(host, new RdpFileDropProtocol.Frame("finish"), ct);
            Check(await receiving == original && File.ReadAllText(Path.Combine(original, Path.GetFileName(source))) == "synthetic only" &&
                !Directory.EnumerateFileSystemEntries(other).Any(), "publish only into the pinned directory");
        });

        await ExchangeAsync(async (host, receiving) =>
        {
            string proposed = await RdpFileDropTransfer.ReadDestinationAsync(host, ct);
            Check(!await RdpFileDropTransfer.ApproveDestinationAsync(host, proposed, (_, _) => Task.FromResult(false), () => true, ct) &&
                await receiving == null, "cancel cleanly ends the negotiation");
        });

        await ExchangeAsync(async (host, receiving) =>
        {
            await RdpFileDropTransfer.ReadDestinationAsync(host, ct);
            await BgiQueuePipe.WriteAsync(host, new RdpFileDropProtocol.Frame("approve", other), ct);
            await Reject(() => receiving, "approval for a different directory");
        });

        await ExchangeAsync(async (host, receiving) =>
        {
            await RdpFileDropTransfer.ReadDestinationAsync(host, ct);
            await BgiQueuePipe.WriteAsync(host, new RdpFileDropProtocol.Frame("file", "early.txt"), ct);
            await Reject(() => receiving, "data before directory approval");
        });

        await ExchangeAsync(async (host, _) =>
        {
            string proposed = await RdpFileDropTransfer.ReadDestinationAsync(host, ct);
            bool authorized = true;
            await ExpectCancellation(() => RdpFileDropTransfer.ApproveDestinationAsync(host, proposed, (_, _) =>
            {
                authorized = false; // Simulate resize, disconnect, or authorization revocation during the dialog.
                return Task.FromResult(true);
            }, () => authorized, ct));
        });

        await ExchangeAsync(async (host, _) =>
        {
            string proposed = await RdpFileDropTransfer.ReadDestinationAsync(host, ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(80));
            var unfinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await ExpectCancellation(() => RdpFileDropTransfer.ApproveDestinationAsync(host, proposed,
                (_, _) => unfinished.Task, () => true, timeout.Token));
        });

        bool desktopReady = true;
        await ExchangeAsync(async (host, receiving) =>
        {
            string proposed = await RdpFileDropTransfer.ReadDestinationAsync(host, ct);
            Volatile.Write(ref desktopReady, false);
            await BgiQueuePipe.WriteAsync(host, new RdpFileDropProtocol.Frame("approve", proposed), ct);
            await Reject(() => receiving, "approval after the target desktop locks");
        }, () =>
        {
            if (!Volatile.Read(ref desktopReady)) throw new IOException("fixture desktop is no longer Default");
        });

        await ExchangeAsync(async (host, receiving) =>
        {
            await RdpFileDropTransfer.ReadDestinationAsync(host, ct);
            host.Dispose();
            await Reject(() => receiving, "disconnected pending approval");
        });

        using var oldAgent = await MakeInput(new RdpFileDropProtocol.Frame("ready"));
        await Reject(() => RdpFileDropTransfer.ReadDestinationAsync(oldAgent, ct), "legacy receiver without proposal");
        Check(Directory.EnumerateFileSystemEntries(original).Count() == 1 && !Directory.EnumerateFileSystemEntries(other).Any(),
            "cancelled, changed, expired and legacy transfers create no files or staging directories");
        Console.WriteLine("PASS pinned destination, visible approval, decline, stale or locked target, timeout, disconnect, and legacy rejection");

        async Task ExchangeAsync(Func<NamedPipeServerStream, Task<string?>, Task> test, Action? validateDesktop = null)
        {
            string endpoint = "SoulLinkDropApproval-" + Guid.NewGuid().ToString("N");
            using var host = new NamedPipeServerStream(endpoint, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using var recipient = RdpFileDropReceiver.CreateDropConnection(endpoint);
            var connected = host.WaitForConnectionAsync(ct);
            await recipient.ConnectAsync(ct);
            await connected;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var receiving = WindowsIdentity.RunImpersonatedAsync(ordinary,
                () => RdpFileDropReceiver.ReceiveApprovedAsync(recipient, original, validateDesktop ?? (() => { }), request.Token));
            try { await test(host, receiving); }
            finally
            {
                await request.CancelAsync();
                try { await receiving; } catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException) { }
            }
        }
    }
    finally
    {
        string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (Path.GetDirectoryName(scratch) == temp && Path.GetFileName(scratch).StartsWith("SoulLinkDropApproval-", StringComparison.Ordinal))
            Directory.Delete(scratch, recursive: true);
    }
}

static async Task CheckReadWritePipeAsync(SecurityIdentifier user, Microsoft.Win32.SafeHandles.SafeAccessTokenHandle ordinary,
    CancellationToken ct)
{
    var security = new PipeSecurity();
    security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
    security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
    security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
        PipeAccessRights.FullControl, AccessControlType.Deny));
    string endpoint = "SoulLinkDropReadWrite-" + Guid.NewGuid().ToString("N");
    using var host = NamedPipeServerStreamAcl.Create(endpoint, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
    var connected = host.WaitForConnectionAsync(ct);
    await WindowsIdentity.RunImpersonatedAsync(ordinary, async () =>
    {
        var principal = new WindowsPrincipal(WindowsIdentity.GetCurrent());
        Check(!principal.IsInRole(WindowsBuiltInRole.Administrator), "pipe client has ordinary Windows rights");
        using var client = RdpFileDropReceiver.CreateDropConnection(endpoint);
        await client.ConnectAsync(ct);
        await connected;
        var sent = BgiQueuePipe.ReadAsync<RdpFileDropProtocol.Frame>(host, ct);
        await BgiQueuePipe.WriteAsync(client, new RdpFileDropProtocol.Frame("probe"), ct);
        Check((await sent).Kind == "probe", "exact guest read/write rights");
        var received = BgiQueuePipe.ReadAsync<RdpFileDropProtocol.Frame>(client, ct);
        await BgiQueuePipe.WriteAsync(host, new RdpFileDropProtocol.Frame("ack"), ct);
        Check((await received).Kind == "ack", "guest receives host data");
    });
    Console.WriteLine("PASS ordinary-user duplex pipe without CreateNewInstance permission");
}

static async Task ExpectCancellation(Func<Task> operation)
{
    try { await operation(); }
    catch (OperationCanceledException) { return; }
    throw new InvalidOperationException("The approval should have been cancelled");
}

static async Task<MemoryStream> MakeInput(params RdpFileDropProtocol.Frame[] frames)
{
    var input = new MemoryStream();
    foreach (var frame in frames) await BgiQueuePipe.WriteAsync(input, frame, CancellationToken.None);
    input.Position = 0;
    return input;
}

static async Task Reject(Func<Task> action, string description)
{
    try { await action(); }
    catch (Exception ex) when (ex is IOException or InvalidDataException) { return; }
    throw new InvalidOperationException("Accepted " + description);
}

static void Check(bool passed, string description)
{
    if (!passed) throw new InvalidOperationException("Failed " + description);
}

namespace SoulLink.Services
{
    // These stubs keep the check independent of the running desktop and relay.
    internal sealed class RelayClient
    {
        internal string UserName => "";
        internal string PipeName => "";
        internal static RelayClient? FindLiveBySession(int _) => null;
        internal static RelayClient? FindBySession(int _) => null;
        internal bool MatchesFileDropPeer(SecurityIdentifier _, out uint pid) { pid = 0; return false; }
        internal sealed record DropReply(bool Ok, string Message, string Info);
        internal Task<DropReply?> BeginFileDropAsync(string _, SecurityIdentifier __,
            int x, int y, CancellationToken ct) => throw new NotSupportedException();
    }

    internal static class WtsSessionQuery
    {
        internal static (string User, string Domain) AccountForSession(int _) => ("", "");
    }

    internal static class RdpSessionOperation
    {
        internal sealed record Session(int Id, string OwnerSid, long LogonTime, string State);
        internal static Session? Inspect(int _) => null;
    }

    internal static class AppIdentity
    {
        internal static string ResolveSelfExe() => Environment.ProcessPath ?? "";
    }
}
