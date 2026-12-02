using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.CommunityRuntime;

internal sealed class AppContainerLauncher : IDisposable
{
    private const long MaxPackageBytes = 64L * 1024 * 1024;
    private const int MaxPackageFiles = 256;
    // A package entry can introduce up to 119 implicit directories within a 240-character path.
    private const int MaxPackageEntries = MaxPackageFiles * 120;
    private readonly string _profile = "SoulLink.Community." + Guid.NewGuid().ToString("N");
    private readonly string _directory;
    private bool _profileCreated;
    private SafeFileHandle? _job;
    private SafeFileHandle? _process;

    private AppContainerLauncher()
    {
        _directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SoulLink", "CommunityRuntime", _profile);
    }

    internal static AppContainerLauncher Launch(string runnerPath, string packageDirectory,
        AnonymousPipeServerStream input, AnonymousPipeServerStream output, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063))
            throw new PlatformNotSupportedException("社区模块需要支持低权限 AppContainer 的 Windows。");

        var launcher = new AppContainerLauncher();
        try
        {
            launcher.Start(runnerPath, packageDirectory, input, output, cancellationToken);
            return launcher;
        }
        catch
        {
            launcher.Dispose();
            throw;
        }
    }

    private void Start(string runnerPath, string packageDirectory, AnonymousPipeServerStream input,
        AnonymousPipeServerStream output, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int result = SandboxNative.CreateAppContainerProfile(_profile, _profile, "SoulLink community module",
            IntPtr.Zero, 0, out var sid);
        Marshal.ThrowExceptionForHR(result);
        _profileCreated = true;
        try
        {
            string executable = StageFiles(runnerPath, packageDirectory, new SecurityIdentifier(sid), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            LaunchSuspended(executable, sid, input.ClientSafePipeHandle, output.ClientSafePipeHandle);
        }
        finally
        {
            SandboxNative.FreeSid(sid);
        }
    }

    private string StageFiles(string runnerPath, string packageDirectory, SecurityIdentifier sid,
        CancellationToken cancellationToken)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new InvalidOperationException("无法确定社区模块运行目录的所有者。");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags descendants = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
            descendants, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, descendants, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute,
            descendants, PropagationFlags.None, AccessControlType.Allow));
        Directory.CreateDirectory(Path.GetDirectoryName(_directory)!);
        new DirectoryInfo(_directory).Create(security);
        RequireRegularEntry(_directory);

        string runtimeDirectory = Path.Combine(_directory, "runner");
        Directory.CreateDirectory(runtimeDirectory);
        string runnerDirectory = Path.GetDirectoryName(runnerPath)!;
        string runnerName = Path.GetFileNameWithoutExtension(runnerPath);
        string executableName = Path.GetFileName(runnerPath);
        foreach (string name in new[] { executableName, runnerName + ".dll", runnerName + ".deps.json",
            runnerName + ".runtimeconfig.json", "SoulLink.ModuleSdk.dll" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            string source = Path.Combine(runnerDirectory, name);
            RequireRegularEntry(source);
            CopyFile(source, Path.Combine(runtimeDirectory, name), MaxPackageBytes, cancellationToken);
        }

        RequireRegularEntry(packageDirectory);
        var pending = new Stack<(string Source, string Target)>();
        pending.Push((packageDirectory, Path.Combine(_directory, "package")));
        long remaining = MaxPackageBytes;
        int entries = 0;
        int files = 0;
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(directory.Target);
            foreach (string source in Directory.EnumerateFileSystemEntries(directory.Source))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++entries > MaxPackageEntries)
                    throw new InvalidDataException("社区模块文件数量超出限制。");

                string target = Path.Combine(directory.Target, Path.GetFileName(source));
                if ((RequireRegularEntry(source) & FileAttributes.Directory) != 0)
                    pending.Push((source, target));
                else
                {
                    if (++files > MaxPackageFiles)
                        throw new InvalidDataException("社区模块文件数量超出限制。");
                    remaining -= CopyFile(source, target, remaining, cancellationToken);
                }
            }
        }
        return Path.Combine(runtimeDirectory, executableName);
    }

    private static FileAttributes RequireRegularEntry(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("社区模块运行文件不能包含重解析点。");
        return attributes;
    }

    private static long CopyFile(string source, string target, long maximum, CancellationToken cancellationToken)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > maximum)
            throw new InvalidDataException("社区模块运行文件超出大小限制。");

        // Create the copy with the staging directory's ACL, independent of the source ACL.
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("社区模块运行文件不能包含重解析点。");
        cancellationToken.ThrowIfCancellationRequested();
        input.CopyTo(output);
        return output.Length;
    }

    private void LaunchSuspended(string executable, IntPtr sid, SafePipeHandle childInput, SafePipeHandle childOutput)
    {
        _job = SandboxNative.CreateRestrictedJob();
        using var errorOutput = SandboxNative.OpenInheritableNullOutput();
        using var attributes = new SandboxNative.AttributeList(5);
        attributes.Add(SandboxNative.SecurityCapabilitiesAttribute, new SandboxNative.SecurityCapabilities { AppContainerSid = sid });
        attributes.Add(SandboxNative.AllApplicationPackagesPolicyAttribute, 1u);
        attributes.Add(SandboxNative.ChildProcessPolicyAttribute, 1u);
        attributes.Add(SandboxNative.JobListAttribute, _job.DangerousGetHandle());
        attributes.AddHandles(SandboxNative.HandleListAttribute, childInput.DangerousGetHandle(),
            childOutput.DangerousGetHandle(), errorOutput.DangerousGetHandle());

        var startup = new SandboxNative.StartupInfoEx
        {
            StartupInfo = new SandboxNative.StartupInfo
            {
                Size = Marshal.SizeOf<SandboxNative.StartupInfoEx>(),
                Flags = SandboxNative.StartfUseStdHandles,
                StdInput = childInput.DangerousGetHandle(),
                StdOutput = childOutput.DangerousGetHandle(),
                StdError = errorOutput.DangerousGetHandle(),
            },
            AttributeList = attributes.Handle,
        };

        string runnerDirectory = Path.GetDirectoryName(executable)!;
        string packageDirectory = Path.Combine(_directory, "package");
        var command = new StringBuilder($"\"{executable}\" \"{packageDirectory}\"");
        IntPtr environment = Marshal.StringToHGlobalUni(CreateEnvironment(runnerDirectory));
        try
        {
            const uint flags = SandboxNative.CreateSuspended | SandboxNative.CreateUnicodeEnvironment |
                SandboxNative.ExtendedStartupInfoPresent | SandboxNative.DetachedProcess;
            if (!SandboxNative.CreateProcess(executable, command, IntPtr.Zero, IntPtr.Zero, true, flags,
                    environment, runnerDirectory, ref startup, out var processInfo))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法启动社区模块 AppContainer。");

            _process = new SafeFileHandle(processInfo.Process, ownsHandle: true);
            using var thread = new SafeFileHandle(processInfo.Thread, ownsHandle: true);
            AppContainerToken.Verify(_process, sid);
            if (SandboxNative.ResumeThread(thread) == uint.MaxValue)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法运行社区模块进程。");
            GC.KeepAlive(childInput);
            GC.KeepAlive(childOutput);
            GC.KeepAlive(errorOutput);
        }
        finally
        {
            Marshal.FreeHGlobal(environment);
        }
    }

    private static string CreateEnvironment(string runnerDirectory)
    {
        string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string windows = Path.GetDirectoryName(system)!;
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        // Windows needs LOCALAPPDATA when constructing the AppContainer environment.
        return $"DOTNET_EnableDiagnostics=0\0DOTNET_ROOT={dotnet}\0LOCALAPPDATA={localAppData}\0" +
            $"PATH={system}\0SystemRoot={windows}\0" +
            $"TEMP={runnerDirectory}\0TMP={runnerDirectory}\0WINDIR={windows}\0\0";
    }

    internal uint? TryGetExitCode()
    {
        var process = _process;
        try
        {
            if (process is { IsClosed: false } && SandboxNative.WaitForSingleObject(process, 0) == 0 &&
                SandboxNative.GetExitCodeProcess(process, out uint code))
                return code;
        }
        catch (ObjectDisposedException) { }
        return null;
    }

    public void Dispose()
    {
        // Closing the only job handle also terminates the runner when SoulLink crashes.
        Interlocked.Exchange(ref _job, null)?.Dispose();
        using var process = Interlocked.Exchange(ref _process, null);
        if (process is not null)
            SandboxNative.WaitForSingleObject(process, 2000);

        if (_profileCreated)
        {
            SandboxNative.DeleteAppContainerProfile(_profile);
            _profileCreated = false;
        }

        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
