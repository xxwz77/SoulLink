using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;

namespace SoulLink.Relay;

internal static partial class SessionExplorer
{
    internal const string BgiCommand = "roleBgiStartV1";
    internal sealed record BgiRequest(Binding Session, string Exe, string Arguments, string WorkingDirectory, bool CheckOnly);

    internal static uint RunRoleBgi(BgiRequest request)
    {
        using var current = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        if (request.Session == null || identity.User?.Value != request.Session.OwnerSid ||
            Inspect(current.SessionId) != request.Session || !BgiSessionLaunch.TryExecutable(request.Exe, out var exe) ||
            !TryNormalizePath(request.WorkingDirectory, out var directory) || !Directory.Exists(directory) ||
            request.Arguments is not { Length: <= 24000 } || request.Arguments.Any(char.IsControl) || !File.Exists(exe))
            throw new InvalidOperationException("目标账号、会话或 BetterGI 路径无效。");

        using var ordinary = RdpFileDropProtocol.OpenDesktopToken(identity.User!, current.SessionId, primary: true);
        WindowsIdentity.RunImpersonated(ordinary, () =>
        {
            if (!RdpFileDropProtocol.IsLocalDrive(Path.GetPathRoot(exe)!) ||
                !RdpFileDropProtocol.IsLocalDrive(Path.GetPathRoot(directory)!))
                throw new InvalidOperationException("BetterGI 需要本机磁盘上的路径。");
            using var image = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (BgiSessionLaunch.ReadManifestLevel(exe) == "requireAdministrator")
                throw new Win32Exception(740);
        });
        if (request.CheckOnly) return 0;
        return CreateDesktopChild(ordinary, exe, $"\"{exe}\" {request.Arguments}", directory, true);
    }
}
