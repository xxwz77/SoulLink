#if NATIVE_RDP_CONNECTION_WORKER
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.Services;

internal sealed partial class NativeRdpWorkerProcess
{
    private const string WorkerReceiptName = "verified-worker.json";
    private const int MaximumReceiptBytes = 4096;

    private sealed record WorkerReceipt(Guid Attempt, string HostImage, string ImageName, long ImageBytes,
        int HostPid, long HostBirth, int WorkerPid, long WorkerBirth, string ImageSha256);

    // This receipt is written in the high-integrity attempt directory after authenticated bootstrap.
    private static void WriteWorkerReceipt(Guid attempt, string hostImage, string image, Process worker, ReadOnlySpan<byte> digest)
    {
        try
        {
            using var host = Process.GetCurrentProcess();
            var receipt = new WorkerReceipt(attempt, hostImage, Path.GetFileName(image), new FileInfo(image).Length,
                host.Id, Birth(host), worker.Id, Birth(worker), Convert.ToHexString(digest));
            using var stream = new FileStream(Path.Combine(Path.GetDirectoryName(image)!, WorkerReceiptName),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
            JsonSerializer.Serialize(stream, receipt);
            stream.Flush(flushToDisk: true);
        }
        catch (Exception error) when (IsCacheAccessError(error))
        {
            // An optional cache record cannot interrupt a verified connection.
        }
    }

    internal static Task<int> ReclaimAbandonedWorkersAsync() => Task.Run(() =>
    {
        if (!SoulLinkRdpModule.CanUseHost()) return 0;
        int reclaimed = 0;
        try
        {
            string root = WorkerRoot;
            if (!Directory.Exists(root)) return 0;
            RequireOrdinaryPath(root);
            using var rootLock = LockDirectory(root);
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is not { } owner) return 0;
            foreach (string directory in Directory.EnumerateDirectories(root))
            {
                if (Guid.TryParseExact(Path.GetFileName(directory), "N", out var attempt) &&
                    attempt != Guid.Empty && TryReclaim(directory, attempt, owner))
                    reclaimed++;
            }
        }
        catch (Exception error) when (IsCacheAccessError(error)) { }
        return reclaimed;
    });

    private static bool TryReclaim(string directory, Guid attempt, SecurityIdentifier owner)
    {
        try
        {
            using (var directoryLock = LockDirectory(directory))
            {
                RequireOrdinaryPath(directory);
                if (!WorkerDirectoryPolicyMatches(directoryLock, owner)) return false;
                string path = Path.Combine(directory, WorkerReceiptName);
                if (!File.Exists(path)) return false;
                RequireOrdinaryPath(path);
                string image;
                using (var marker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (marker.Length is <= 0 or > MaximumReceiptBytes ||
                        JsonSerializer.Deserialize<WorkerReceipt>(marker) is not { } receipt ||
                        receipt.Attempt != attempt || !SoulLinkRdpModule.IsHostImage(receipt.HostImage) ||
                        !ValidCachedImageName(receipt.ImageName) || receipt.ImageBytes <= 0 ||
                        receipt.ImageSha256 is not { Length: 64 } || receipt.HostPid == receipt.WorkerPid ||
                        !ProcessGenerationHasExited(receipt.HostPid, receipt.HostBirth) ||
                        !ProcessGenerationHasExited(receipt.WorkerPid, receipt.WorkerBirth))
                        return false;

                    image = Path.Combine(directory, receipt.ImageName);
                    foreach (string item in Directory.EnumerateFileSystemEntries(directory))
                        if (!EqualPath(item, path) && !EqualPath(item, image)) return false;
                    if (File.Exists(image))
                    {
                        RequireOrdinaryPath(image);
                        using (var stream = OpenImage(image))
                        {
                            if (stream.Length != receipt.ImageBytes ||
                                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream), Convert.FromHexString(receipt.ImageSha256)))
                                return false;
                        }
                        File.Delete(image);
                    }
                }
                File.Delete(path);
            }
            Directory.Delete(directory);
            return true;
        }
        catch (Exception error) when (IsCacheAccessError(error) || error is JsonException or FormatException)
        {
            return false;
        }
    }

    private static bool ValidCachedImageName(string? value) =>
        value is { Length: > 0 } && Path.GetFileName(value) == value &&
        value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        value.StartsWith("SoulLinkRDP·", StringComparison.Ordinal) &&
        value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    private static long Birth(Process process) => process.StartTime.ToFileTimeUtc();

    private static bool ProcessGenerationHasExited(int pid, long birth)
    {
        if (pid <= 0 || birth <= 0) return false;
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return true; }
        using (process)
            return process.HasExited || Birth(process) != birth;
    }

    private static bool IsCacheAccessError(Exception error) =>
        error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException;

    private static bool WorkerDirectoryPolicyMatches(SafeFileHandle handle, SecurityIdentifier owner)
    {
        const uint OwnerDaclAndLabel = 0x15;
        if (GetSecurityInfo(handle, 1, OwnerDaclAndLabel, out var actualOwner, out _, out var dacl,
            out var label, out var descriptor) != 0) return false;
        try
        {
            const ushort ProtectedDacl = 0x1000;
            if (actualOwner == IntPtr.Zero || !owner.Equals(new SecurityIdentifier(actualOwner)) ||
                !GetSecurityDescriptorControl(descriptor, out ushort control, out _) || (control & ProtectedDacl) == 0 ||
                dacl == IntPtr.Zero || Marshal.ReadInt16(dacl, 4) != 2 ||
                label == IntPtr.Zero || Marshal.ReadInt16(label, 4) != 1 ||
                !GetAce(label, 0, out var high) || Marshal.ReadByte(high) != 0x11 ||
                Marshal.ReadInt32(high, 4) != 1 ||
                !new SecurityIdentifier(IntPtr.Add(high, 8)).Value.Equals("S-1-16-12288", StringComparison.Ordinal))
                return false;

            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            return ReadWritePrincipal(dacl, 0) is { } first &&
                ReadWritePrincipal(dacl, 1) is { } second &&
                (first.Equals(owner) && second.Equals(system) || first.Equals(system) && second.Equals(owner));
        }
        finally { LocalFree(descriptor); }
    }

    private static SecurityIdentifier? ReadWritePrincipal(IntPtr acl, int index)
    {
        const int FileAllAccess = 0x1F01FF;
        return GetAce(acl, index, out var ace) && Marshal.ReadByte(ace) == 0 &&
            Marshal.ReadInt32(ace, 4) == FileAllAccess ? new SecurityIdentifier(IntPtr.Add(ace, 8)) : null;
    }

    [DllImport("advapi32")]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, uint type, uint info, out IntPtr owner,
        out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);

    [DllImport("advapi32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorControl(IntPtr descriptor, out ushort control, out uint revision);

    [DllImport("advapi32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAce(IntPtr acl, int index, out IntPtr ace);
}
#endif
