#if NATIVE_RDP_CONNECTION_WORKER
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.Services;

internal sealed record NativeRdpWorkerContext(
    NativeRdpWorkerChannel Channel, Guid Attempt, EnduranceSlot Slot, string Login, int HostPid, string HostDirectory,
    string PackageDirectory);

internal sealed partial class NativeRdpWorkerProcess : IAsyncDisposable
{
    internal const string StartupArgument = "--dev-rdp-worker";
    private const byte Challenge = 254;
    private const byte Acknowledgement = 255;
    private const int NonceLength = 32;
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(3);
    private readonly NativeRdpWorkerJob _job;
    private readonly Process _process;
    private readonly string _image;
    private readonly object _exitGate = new();
    private Task? _dispose;
    private int _forcedExit;
    private int _stopRequested;

    private sealed record Bootstrap(Guid Attempt, int HostPid, int WorkerPid,
        EnduranceSlot Slot, string Login, string ImageName, string PackageDirectory, byte[] Nonce, string[]? PayloadHashes);

    internal Guid Attempt { get; }
    internal int ProcessId { get; }
    internal string ImageName => Path.GetFileName(_image);
    internal NativeRdpWorkerChannel Channel { get; }
    internal Task<int> Exited { get; }
    internal SafeProcessHandle ChildHandle => _process.SafeHandle;
    internal bool WasForcedToExit => Volatile.Read(ref _forcedExit) != 0;
    internal void MarkStopRequested() => Volatile.Write(ref _stopRequested, 1);

    private NativeRdpWorkerProcess(Guid attempt, string image, Process process,
        NativeRdpWorkerJob job, NativeRdpWorkerChannel channel)
    {
        Attempt = attempt;
        ProcessId = process.Id;
        _image = image;
        _process = process;
        _job = job;
        Channel = channel;
        Exited = ObserveExitAsync();
    }

    internal static async Task<NativeRdpWorkerProcess> StartAsync(
        EnduranceSlot slot, string login, string? displayName, Guid attempt, string packageDirectory, CancellationToken ct)
    {
        if (!SoulLinkRdpModule.CanUseHost() || Environment.ProcessPath is not { } hostImage ||
            !SoulLinkRdpModule.IsPackagePath(packageDirectory, AppIdentity.ExeDir) ||
            attempt == Guid.Empty || !ValidSlot(slot) || !ValidLogin(login))
            throw new InvalidOperationException("RDP worker is unavailable for this installation or connection.");
        var payload = SoulLinkRdpModule.ReadVerifiedPayload(packageDirectory);
        if (SoulLinkRdpModule.IsExtractedPackage(packageDirectory) && payload == null)
            throw new InvalidOperationException("RDP worker has no verified module payload.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(StartupTimeout);
        var bootstrapToken = deadline.Token;
        string directory = Path.Combine(WorkerRoot, attempt.ToString("N"));
        string image = Path.Combine(directory, MakeImageName(login, displayName, directory.Length));
        bool ownsAttempt = false;
        Process? process = null;
        NativeRdpWorkerJob? job = null;
        NativeRdpWorkerChannel? channel = null;
        try
        {
            bootstrapToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(WorkerRoot);
            RequireOrdinaryPath(WorkerRoot);
            using var rootLock = LockDirectory(WorkerRoot);
            CreateProtectedDirectory(directory);
            ownsAttempt = true;
            RequireOrdinaryPath(directory);
            using var attemptLock = LockDirectory(directory);
            using var source = OpenImage(hostImage);
            string imageName = Path.GetFileName(image);
            byte[] expectedHash;
            bool personalized;
            using (var destination = new FileStream(image, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 64 * 1024, FileOptions.Asynchronous))
                (expectedHash, personalized) = await NativeRdpWorkerImage.DeriveAsync(source, destination, imageName, login, slot,
                    bootstrapToken).ConfigureAwait(false);
            if (!personalized)
                ApplicationLog.Write("rdp-native-startup", "phase=worker-image using-host-file-description", attempt.ToString("N"));
            RequireOrdinaryPath(image);
            using var imageLock = OpenImage(image);
            byte[] imageHash = await SHA256.HashDataAsync(imageLock, bootstrapToken).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(expectedHash, imageHash))
                throw new IOException("RDP worker image did not match the derived executable.");
            var pipe = new NamedPipeServerStream(PipeName(attempt), PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            channel = new(pipe);
            job = new NativeRdpWorkerJob();
            var start = new ProcessStartInfo(image)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(hostImage)!
            };
            start.ArgumentList.Add(StartupArgument);
            start.ArgumentList.Add(attempt.ToString("N"));
            start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            bootstrapToken.ThrowIfCancellationRequested();
            process = Process.Start(start) ?? throw new IOException("Could not start the RDP worker.");
            try { job.Assign(process); }
            catch
            {
                // The Process object holds the exact child created above.
                if (!process.HasExited) process.Kill();
                throw;
            }

            using var listening = CancellationTokenSource.CreateLinkedTokenSource(bootstrapToken);
            using var watchChild = CancellationTokenSource.CreateLinkedTokenSource(bootstrapToken);
            var childExit = process.WaitForExitAsync(watchChild.Token);
            var connection = pipe.WaitForConnectionAsync(listening.Token);
            if (await Task.WhenAny(connection, childExit).ConfigureAwait(false) == childExit)
            {
                await listening.CancelAsync().ConfigureAwait(false);
                bootstrapToken.ThrowIfCancellationRequested();
                throw new IOException($"RDP worker exited before IPC connection (exit={process.ExitCode}).");
            }
            await connection.ConfigureAwait(false);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint peer) || peer != (uint)process.Id ||
                !SameDesktopIdentity(process.Id) || !EqualPath(process.MainModule?.FileName, image))
                throw new IOException("RDP worker process identity did not match.");

            var hello = JsonSerializer.SerializeToUtf8Bytes(new Bootstrap(attempt, Environment.ProcessId,
                process.Id, slot, login, imageName, packageDirectory, RandomNumberGenerator.GetBytes(NonceLength), payload?.ForWorker()));
            await channel.SendAsync(Challenge, hello, bootstrapToken).ConfigureAwait(false);
            var reply = await channel.ReceiveAsync(bootstrapToken).ConfigureAwait(false);
            if (reply is not { Kind: Acknowledgement } ||
                reply.Value.Payload.Length != hello.Length + SHA256.HashSizeInBytes ||
                !CryptographicOperations.FixedTimeEquals(hello, reply.Value.Payload.AsSpan(0, hello.Length)) ||
                !CryptographicOperations.FixedTimeEquals(expectedHash, reply.Value.Payload.AsSpan(hello.Length)))
                throw new IOException("RDP worker bootstrap did not match.");

            WriteWorkerReceipt(attempt, hostImage, image, process, expectedHash);
            watchChild.Cancel();
            imageLock.Dispose();
            source.Dispose();
            attemptLock.Dispose();
            return new(attempt, image, process, job, channel);
        }
        catch
        {
            channel?.Dispose();
            job?.Dispose();
            if (process != null)
            {
                await WaitForExitBoundedAsync(process).ConfigureAwait(false);
                process.Dispose();
            }
            if (ownsAttempt) RemoveImage(image);
            throw;
        }
    }

    internal static async Task<int> RunChildAsync(
        string[] arguments, Func<NativeRdpWorkerContext, CancellationToken, Task> run)
    {
        if (arguments is not [StartupArgument, var encodedAttempt, var encodedPid] ||
            !Guid.TryParseExact(encodedAttempt, "N", out var attempt) || attempt == Guid.Empty ||
            !int.TryParse(encodedPid, NumberStyles.None, CultureInfo.InvariantCulture, out int hostPid) ||
            hostPid <= 0 || hostPid == Environment.ProcessId || !Environment.UserInteractive ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SOULLINK_CONFIG")) ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SOULLINK_DATA_DIR")) ||
            Environment.ProcessPath is not { } image)
            return 2;

        using var parent = Process.GetProcessById(hostPid);
        _ = parent.SafeHandle;
        if (parent.MainModule?.FileName is not { } hostImage || !SoulLinkRdpModule.IsHostImage(hostImage) ||
            Path.GetDirectoryName(hostImage) is not { } hostDirectory ||
            !EqualPath(Path.GetDirectoryName(image), Path.Combine(RootFor(hostDirectory), attempt.ToString("N"))) ||
            File.Exists(Path.Combine(hostDirectory, "config.portable.json")) ||
            !SameDesktopIdentity(hostPid))
            return 2;

        RequireOrdinaryPath(image);
        using var deadline = new CancellationTokenSource(StartupTimeout);
        var bootstrapToken = deadline.Token;
        using var pipe = new NamedPipeClientStream(".", PipeName(attempt), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        using var channel = new NativeRdpWorkerChannel(pipe);
        await pipe.ConnectAsync(bootstrapToken);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint peer) ||
            peer != (uint)hostPid || parent.HasExited)
            return 2;

        var request = await channel.ReceiveAsync(bootstrapToken);
        if (request is not { Kind: Challenge, Payload.Length: > 0 and <= 4096 }) return 2;
        var hello = request.Value.ReadJson<Bootstrap>();
        if (hello.Attempt != attempt || hello.HostPid != hostPid || hello.WorkerPid != Environment.ProcessId ||
            !ValidSlot(hello.Slot) || !ValidLogin(hello.Login) || hello.Nonce is not { Length: NonceLength } ||
            !SoulLinkRdpModule.IsPackagePath(hello.PackageDirectory, hostDirectory) ||
            !EqualPath(Path.GetFileName(image), hello.ImageName) ||
            !hello.ImageName.StartsWith($"SoulLinkRDP·{hello.Login}·", StringComparison.Ordinal) ||
            !hello.ImageName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return 2;
        var payload = SoulLinkRdpModule.VerifiedPayload.FromWorker(hello.PayloadHashes);
        if (SoulLinkRdpModule.IsExtractedPackage(hello.PackageDirectory) ? payload == null : hello.PayloadHashes != null)
            return 2;

        byte[] childHash;
        using (var source = OpenImage(hostImage))
        using (var child = OpenImage(image))
        {
            if (source.Length != child.Length) return 2;
            var (expectedHash, _) = await NativeRdpWorkerImage.DeriveAsync(source, null, Path.GetFileName(image),
                hello.Login, hello.Slot, bootstrapToken);
            childHash = await SHA256.HashDataAsync(child, bootstrapToken);
            if (!CryptographicOperations.FixedTimeEquals(expectedHash, childHash))
                return 2;
        }
        using var packageProof = payload == null ? null : SoulLinkRdpModule.RegisterVerifiedPayload(hello.PackageDirectory, payload);
        byte[] acknowledgement = new byte[request.Value.Payload.Length + childHash.Length];
        request.Value.Payload.CopyTo(acknowledgement, 0);
        childHash.CopyTo(acknowledgement, request.Value.Payload.Length);
        await channel.SendAsync(Acknowledgement, acknowledgement, bootstrapToken);
        using var lifetime = new CancellationTokenSource();
        using var watchParent = new CancellationTokenSource();
        var parentExit = CancelOnParentExitAsync(parent, lifetime, watchParent.Token);
        try
        {
            await run(new(channel, attempt, hello.Slot, hello.Login, hostPid, hostDirectory, hello.PackageDirectory), lifetime.Token);
            return 0;
        }
        finally
        {
            await watchParent.CancelAsync();
            await parentExit;
        }
    }

    private static async Task CancelOnParentExitAsync(Process parent, CancellationTokenSource lifetime, CancellationToken stop)
    {
        try
        {
            await parent.WaitForExitAsync(stop).ConfigureAwait(false);
            await lifetime.CancelAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private async Task<int> ObserveExitAsync()
    {
        try
        {
            await _process.WaitForExitAsync().ConfigureAwait(false);
            int code = _process.ExitCode;
            ApplicationLog.Write("rdp-native-startup",
                $"stage=worker-exit host={Environment.ProcessId} pid={ProcessId} exit=0x{code:X8} stop_requested={Volatile.Read(ref _stopRequested)} stop_timeout={WasForcedToExit}",
                Attempt.ToString("N"));
            return code;
        }
        finally
        {
            Channel.Dispose();
            _job.Dispose();
            _process.Dispose();
            RemoveImage(_image);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_exitGate) return new(_dispose ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        Channel.Dispose();
        try { await Exited.WaitAsync(ExitTimeout).ConfigureAwait(false); }
        catch (TimeoutException) { Volatile.Write(ref _forcedExit, 1); }
        finally { _job.Dispose(); }

        try { await Exited.WaitAsync(ExitTimeout).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            ApplicationLog.Write("rdp-native-startup", $"phase=worker-exit waiting-after-job-close pid={ProcessId}",
                Attempt.ToString("N"));
            await Exited.ConfigureAwait(false);
        }
    }

    private static async Task WaitForExitBoundedAsync(Process process)
    {
        using var timeout = new CancellationTokenSource(ExitTimeout);
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
    }

    private static bool ValidSlot(EnduranceSlot slot) => slot is EnduranceSlot.A2 or EnduranceSlot.A3;
    internal static bool ValidLogin(string? login) => login is { Length: > 0 and <= 64 } &&
        string.Equals(login, SafeNamePart(login, 64), StringComparison.Ordinal);
    private static string PipeName(Guid attempt) => "SoulLink.Dev.RdpWorker." + attempt.ToString("N");
    private static string WorkerRoot => RootFor(AppIdentity.ExeDir);
    private static string RootFor(string hostDirectory)
    {
#if SOULLINK_DEV_MODULE_UPDATES
        return Path.Combine(hostDirectory, "rdp-workers");
#else
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(local)) throw new IOException("The RDP worker profile directory is unavailable.");
        return Path.Combine(local, "SoulLinkRdpConnectionWorkers");
#endif
    }
    private static bool EqualPath(string? first, string second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private static bool SameDesktopIdentity(int pid)
    {
        var own = BrokerSecurity.InspectProcess(Environment.ProcessId);
        var peer = BrokerSecurity.InspectProcess(pid);
        return own.Sid.Length != 0 && own.Sid == peer.Sid &&
            own.SessionId == peer.SessionId && own.Elevated && peer.Elevated;
    }

    private static string MakeImageName(string login, string? displayName, int directoryLength)
    {
        const int maxProcessPath = 259; // CreateProcess application paths can be limited to MAX_PATH.
        const string suffix = ".exe";
        string prefix = $"SoulLinkRDP·{login}·";
        int maxLabel = Math.Min(96, maxProcessPath - directoryLength - 1 - prefix.Length - suffix.Length);
        if (maxLabel <= 0) throw new PathTooLongException("The RDP worker profile path is too long.");
        string label = SafeNamePart(displayName, maxLabel);
        if (label.Length == 0) label = SafeNamePart(login, maxLabel);
        return prefix + label + suffix;
    }

    private static string SafeNamePart(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var safe = new StringBuilder();
        char[] invalid = Path.GetInvalidFileNameChars();
        foreach (var rune in value.Trim().EnumerateRunes())
        {
            if (safe.Length + rune.Utf16SequenceLength > maximumLength) break;
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format ||
                rune.IsAscii && Array.IndexOf(invalid, (char)rune.Value) >= 0)
                safe.Append('_');
            else
                safe.Append(rune.ToString());
        }
        return safe.ToString().TrimEnd(' ', '.');
    }

    private static FileStream OpenImage(string image) =>
        new(image, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);

    private static void RequireOrdinaryPath(string path)
    {
        for (string? entry = path; entry != null; entry = Path.GetDirectoryName(entry))
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("RDP worker path contains a reparse point.");
    }

    private static void CreateProtectedDirectory(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is not { } owner || !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("RDP worker requires an elevated desktop.");
        // The elevated executable and its DLL search directory are writable only from high integrity.
        string sddl = $"O:{owner.Value}D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;{owner.Value})S:(ML;OICI;NW;;;HI)";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out var descriptor, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the RDP worker directory policy.");
        try
        {
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            if (!CreateDirectoryW(path, ref attributes))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not reserve the RDP worker directory.");
        }
        finally { LocalFree(descriptor); }
    }

    private static SafeFileHandle LockDirectory(string path)
    {
        const uint OpenDirectory = 0x02200000; // BACKUP_SEMANTICS | OPEN_REPARSE_POINT
        const uint ReadDirectoryAndPolicy = 0x20001;
        var handle = CreateFileW(path, ReadDirectoryAndPolicy, 3, IntPtr.Zero, 3, OpenDirectory, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new Win32Exception(error, "Could not lock the RDP worker directory.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr Descriptor;
        public int InheritHandle;
    }

    private static void RemoveImage(string image)
    {
        try
        {
            string directory = Path.GetDirectoryName(image)!;
            if (!Directory.Exists(directory)) return;
            RequireOrdinaryPath(directory);
            File.Delete(image);
            File.Delete(Path.Combine(directory, WorkerReceiptName));
            Directory.Delete(directory);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string directory, ref SecurityAttributes attributes);

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr attributes, uint creationDisposition, uint flags, IntPtr template);

    [DllImport("advapi32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision,
        out IntPtr descriptor, IntPtr size);

    [DllImport("kernel32")]
    private static extern IntPtr LocalFree(IntPtr allocation);
}
#endif
