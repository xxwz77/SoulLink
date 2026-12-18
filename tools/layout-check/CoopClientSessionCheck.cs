using System.Security.Principal;
using SoulLink.Services;

using var identity = WindowsIdentity.GetCurrent();
BrokerSecurity.Owner = identity.User!.Value;
var id = SessionService.CurrentSessionId;
if (QuickActionPlan.IsPhysicalConsoleSession(id)) throw new Exception("Fixture must be a non-console session.");
Check(true, "active standalone RDP");
BrokerSecurity.Session = id + 1;
Check(false, "other session");
BrokerSecurity.Session = id;
BrokerSecurity.Owner = "S-1-0-0";
Check(false, "owner mismatch");
BrokerSecurity.Owner = identity.User.Value;
WtsSessionQuery.State = "Disconnected";
Check(false, "inactive login");
WtsSessionQuery.State = "Active";
WtsSessionQuery.Domain = "";
Check(false, "unknown identity");
Console.WriteLine("PASS standalone non-console login, cross-session, SID, disconnected and unknown owner checks");

static void Check(bool allowed, string reason)
{
    if ((QuickActionPlan.ResolveCurrentPrimarySession() != null) != allowed) throw new Exception(reason);
}

namespace SoulLink.Models
{
    internal sealed record Account(string UserName);
}

namespace SoulLink.Services
{
    internal static class SessionService
    {
        internal static int CurrentSessionId => 424242;
        internal static string BareName(string user) => user;
    }

    internal static class BrokerSecurity
    {
        internal static int Session = SessionService.CurrentSessionId;
        internal static string Owner = "";
        internal static (int SessionId, string Sid) InspectProcess(int pid) => (Session, Owner);
    }

    internal static class WtsSessionQuery
    {
        internal static string Domain = Environment.UserDomainName;
        internal static string State = "Active";
        internal static (string, string) AccountForSession(int id) => (Environment.UserName, Domain);
        internal sealed record Login(int Id, string State, string Domain, string UserName);
        internal static Login[] Enumerate(bool includeDomain) =>
            [new(BrokerSecurity.Session, State, Domain, Environment.UserName)];
    }

    internal static class RdpSessionOperation
    {
        internal static string? ResolveOwner(string user) => null;
    }
}
