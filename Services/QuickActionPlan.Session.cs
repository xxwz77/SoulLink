using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using SoulLink.Models;

namespace SoulLink.Services;

public static partial class QuickActionPlan
{
    internal sealed record PrimarySession(int Id, string UserName, string OwnerSid);

    internal static bool IsPhysicalConsoleSession(int sessionId)
        => sessionId > 0 && (uint)sessionId == WTSGetActiveConsoleSessionId();

    internal static bool MatchesCurrentPrimarySession(int sessionId, string ownerSid)
        => ResolveCurrentPrimarySession() is { } primary && primary.Id == sessionId && primary.OwnerSid == ownerSid;

    internal static bool CanUseCurrentPrimarySession(Account account, PrimarySession session)
    {
        string user = account.UserName.Trim();
        if (!string.Equals(SessionService.BareName(user), session.UserName, StringComparison.OrdinalIgnoreCase))
            return false;

        return !user.Contains('\\') || RdpSessionOperation.ResolveOwner(user) == session.OwnerSid;
    }

    internal static bool MatchesSessionOwner(int sessionId, string ownerSid)
    {
        var (user, domain) = WtsSessionQuery.AccountForSession(sessionId);
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(domain)) return false;
        try
        {
            var sid = (SecurityIdentifier)new NTAccount(domain, user).Translate(typeof(SecurityIdentifier));
            return sid.Value == ownerSid;
        }
        catch (IdentityNotMappedException) { return false; }
    }

    internal static PrimarySession? ResolveCurrentPrimarySession()
    {
        if (!Environment.UserInteractive) return null;

        try
        {
            var process = BrokerSecurity.InspectProcess(Environment.ProcessId);
#if COOP_STANDALONE_CLIENT
            // The standalone client runs inside the target login, including RDP sessions.
            if (process.SessionId <= 0 || process.SessionId != SessionService.CurrentSessionId) return null;
#else
            if (!IsPhysicalConsoleSession(process.SessionId)) return null;
#endif
            var session = WtsSessionQuery.Enumerate(includeDomain: true)?.FirstOrDefault(candidate =>
                candidate.Id == process.SessionId && candidate.State == "Active");
            if (session == null || string.IsNullOrWhiteSpace(session.Domain)) return null;
            var sid = (SecurityIdentifier)new NTAccount(session.Domain, session.UserName).Translate(typeof(SecurityIdentifier));
            return sid.Value == process.Sid ? new PrimarySession(session.Id, session.UserName, sid.Value) : null;
        }
        catch { return null; }
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();
}
