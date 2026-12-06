using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using SoulLink.Services;

namespace SoulLink.Relay;

internal static partial class SessionExplorer
{
    internal const string RemoteMaskCommand = "start-remote-mask-v1";
    internal const string RemoteMaskImage = "SoulLink.RdpRemoteMask.exe";
    internal const string RemoteMaskDirectory = "FreeRdp";

    internal sealed record RemoteMaskRequest(string Account, Binding Session, Guid PipeId, string ImageSha256);

    internal static string RemoteMaskPipe(Guid id) => $"SoulLink.Rdp.RemoteMask.v2.{id:N}";

    internal static string? RemoteMaskImagePath(string? digest)
    {
        if (digest is not { Length: 64 }) return null;
        foreach (char character in digest)
            if (!char.IsAsciiHexDigitUpper(character)) return null;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            BrokerProgramProtocol.EngineDirectoryName, RemoteMaskDirectory, digest, RemoteMaskImage);
    }

    internal static uint StartRemoteMask(RemoteMaskRequest request, uint hostPid, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !SessionStillCapture.IsLaunchHost(hostPid) || request.PipeId == Guid.Empty ||
            string.IsNullOrEmpty(request.Account) ||
            !string.Equals(request.Account, Environment.GetEnvironmentVariable(SessionStillCapture.AccountEnvironment),
                StringComparison.Ordinal) || request.Session is not { } session ||
            RemoteMaskImagePath(request.ImageSha256) is not { } path)
            return 0;

        using var current = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate);
        if (current.SessionId != session.SessionId || identity.IsSystem || identity.User is not { } owner ||
            owner.Value != session.OwnerSid || !StillOnTargetDesktop())
            return 0;

        if (!BrokerProgramProtocol.IsProtectedImage(path)) return 0;
        using var image = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(request.ImageSha256), SHA256.HashData(image)))
            return 0;

        // The mask runs without elevation. Use a restricted copy if the resident agent has administrator privileges.
        bool ordinary = IsOrdinary(identity);
        using var restricted = ordinary ? null : RdpFileDropProtocol.OpenCurrentRestrictedToken(owner, current.SessionId);
        if (!StillOnTargetDesktop()) return 0;

        string args = FormattableString.Invariant($"\"{path}\" --pipe {RemoteMaskPipe(request.PipeId)} --host-pid {hostPid}");
        return CreateDesktopChild(restricted ?? identity.AccessToken, path, args, Path.GetDirectoryName(path),
            useDesktopEnvironment: true, inheritRoleToken: ordinary, startHidden: true, directOnly: true);

        bool StillOnTargetDesktop() => !ct.IsCancellationRequested &&
            RdpSessionOperation.Inspect(session.SessionId) is { State: "Active" } actual &&
            actual.OwnerSid == session.OwnerSid && actual.LogonTime == session.LogonTime &&
            RdpSessionOperation.IsSafeRdp(actual, WtsSessionQuery.WTSGetActiveConsoleSessionId()) &&
            AgentSecurity.InputDesktopReady(session.SessionId);
    }
}
