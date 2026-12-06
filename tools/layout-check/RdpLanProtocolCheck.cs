using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SoulLink;
using SoulLink.Models;
using SoulLink.Services;

var root = Directory.CreateTempSubdirectory("SoulLink-RdpLanProtocol-");
try
{
    Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
    Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root.FullName, "config.json"));
    var account = Configure("fixture-user", "paired-b.example");
    var other = Configure("another-user", "paired-c.example");
    var target = ModuleMessaging.RdpTarget.From(account.Account);
    var stamp = target.Stamp();
    Check(stamp.Length == 64 && stamp == target.Stamp() && stamp != (target with { Host = "different-host.example" }).Stamp() &&
        stamp != (target with { Login = "another-user" }).Stamp() && stamp != (target with { Port = 1234 }).Stamp() &&
        stamp != (target with { SessionId = 9 }).Stamp() && stamp != (target with { Binding = "revoked" }).Stamp(), "opaque RDP target stamp changes for all relevant edits");

    await PrimePoll(account, supports: false);
    var rejectedOld = await LanAgentHost.LogoffRdpAsync(account.Account, target, () => true);
    Check(!rejectedOld.Ok && rejectedOld.Message.Contains("尚未确认", StringComparison.Ordinal), "old agents have no implicit RDP logoff permission");
    await PrimePoll(account, supports: true);
    bool permission = true;
    var queued = LanAgentHost.LogoffRdpAsync(account.Account, target, () => permission);
    await PrimePoll(account, supports: false);
    var first = await Claim(account);
    string originalCommand = first.GetProperty("id").GetString()!;
    Check(first.GetProperty("action").GetString() == RdpSessionOperation.SelfLogoffCapability &&
        first.GetProperty("rdpHost").GetString() == target.Host && first.GetProperty("windowsUser").GetString() == target.Login,
        "only capable polls obtain the immutable target-specific command");
    Check(!LanAgentHost.AuthorizeSelfLogoff(other.Account, other.Token, originalCommand), "another paired account cannot confirm the command");
    permission = false;
    Check(!LanAgentHost.AuthorizeSelfLogoff(account.Account, account.Token, originalCommand), "authorization is checked after the agent claims the command");
    LanAgentHost.ReceiveResult(account.Account, account.Token, originalCommand, ok: false, "fixture denied");
    Check(!(await queued).Ok, "declined confirmation yields a failed result");

    permission = true;
    queued = LanAgentHost.LogoffRdpAsync(account.Account, target, () => permission);
    var second = await Claim(account);
    string currentCommand = second.GetProperty("id").GetString()!;
    account.Account.RdpHost = "changed-after-claim.example";
    Check(!LanAgentHost.AuthorizeSelfLogoff(account.Account, account.Token, currentCommand), "changed host cannot be confirmed against an old target snapshot");
    LanAgentHost.ReceiveResult(account.Account, account.Token, currentCommand, ok: false, "fixture denied");
    Check(!(await queued).Ok, "changed target is not reported as successfully logged off");

    account.Account.RdpHost = target.Host;
    queued = LanAgentHost.LogoffRdpAsync(account.Account, target, () => permission);
    var third = await Claim(account);
    string last = third.GetProperty("id").GetString()!;
    LanAgentHost.ReceiveResult(account.Account, account.Token, last, ok: true, "unconfirmed");
    Check(!queued.IsCompleted, "unconfirmed success cannot finish a pending logout");
    Check(LanAgentHost.AuthorizeSelfLogoff(account.Account, account.Token, last) &&
        !LanAgentHost.AuthorizeSelfLogoff(account.Account, account.Token, last), "confirmation is authenticated and single-use");
    LanAgentHost.ReceiveResult(account.Account, account.Token, last, ok: true, "fixture only");
    Check((await queued).Message == "fixture only", "authorized result flows back without touching Windows sessions");

    var local = new Account { UserName = account.Account.UserName, RdpHost = "127.0.0.3" };
    var unpaired = new Account { UserName = account.Account.UserName, RdpHost = "another-fixture-address.example" };
    App.Config.Accounts.AddRange([local, unpaired]);
    Check(AccountScope.UsesLocalDelivery(local) && !AccountScope.UsesLocalDelivery(account.Account) &&
        !AccountScope.UsesLocalDelivery(unpaired) && local.Id != account.Account.Id,
        "two machines can have the same Windows name and different account IDs");
    Check(!LanAgentHost.CanEditPairedEndpoint(account.Account, unpaired.RdpHost, account.Account.EffectiveRdpUserName) &&
        !LanAgentHost.CanEditPairedEndpoint(account.Account, account.Account.RdpHost, other.Account.EffectiveRdpUserName),
        "editing a paired host or Windows login requires the pairing workflow");

    await ManualAgentMode.SetEnabledAsync(true);
    Check(!await ManualAgentMode.StartWaitingAsync(1, account.Account.UserName, account.Account.Id) &&
        !await ManualAgentMode.StartWaitingAsync(1, unpaired.UserName, unpaired.Id),
        "paired and unpaired remote accounts cannot create a local manual relay");
    await ManualAgentMode.SetEnabledAsync(false);
    Check(!LanAgentHost.Online(unpaired.Id) && LanAgentHost.Online(account.Account.Id),
        "manual-mode transition leaves the authenticated remote channel alive");

    foreach (var mode in new[] { AgentDeliveryMode.WindowsService, AgentDeliveryMode.SystemTask })
    {
        App.Config.Settings.UseBrokerChannel = mode == AgentDeliveryMode.WindowsService;
        ManualAgentMode.NotifyLocalDeliveryChanged();
        Check(LanAgentHost.Online(account.Account.Id) && !LanAgentHost.Online(local.Id), $"{mode} coexists with the LAN channel");
        queued = LanAgentHost.LogoffRdpAsync(account.Account, target, () => true);
        var command = await Claim(account);
        string id = command.GetProperty("id").GetString()!;
        Check(LanAgentHost.AuthorizeSelfLogoff(account.Account, account.Token, id) &&
            LanAgentHost.ReceiveResult(account.Account, account.Token, id, ok: true, "mixed fixture") &&
            (await queued).Ok, $"{mode} leaves the qualified LAN command route usable");
    }

    queued = LanAgentHost.LogoffRdpAsync(account.Account, target, () => true);
    string expired = (await Claim(account)).GetProperty("id").GetString()!;
    string replacement = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    account.Account.LanAgentBinding = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(replacement)));
    Check(!LanAgentHost.Online(account.Account.Id) &&
        !LanAgentHost.NoteCheck(account.Account, account.Token) &&
        !LanAgentHost.ReceiveResult(account.Account, account.Token, expired, ok: true, "stale"),
        "rotating a binding clears affirmative state and rejects stale check/result events");
    var stalePoll = await LanAgentHost.PollAsync(account.Account, account.Token, CancellationToken.None, supportsSelfLogoff: true);
    Check(JsonSerializer.SerializeToElement(stalePoll).GetProperty("command").ValueKind == JsonValueKind.Null &&
        !LanAgentHost.Online(account.Account.Id), "a stale poll cannot restore online or claim work");
    Check(LanAgentHost.NoteCheck(account.Account, replacement) && !LanAgentHost.Online(account.Account.Id),
        "current credentials pass diagnostics without reporting a command connection");
    Check(!(await queued).Ok, "the old command ends upon replacing the authenticated channel");
    await PrimePoll((account.Account, replacement), supports: true);
    Check(LanAgentHost.Online(account.Account.Id) && !LanAgentHost.ReceiveResult(account.Account, account.Token, expired, true, "stale"),
        "the new poll goes online without accepting the old receipt");
    LanAgentHost.Unpair(account.Account);
    Check(!LanAgentHost.Online(account.Account.Id) && LanAgentHost.IsPaired(account.Account.Id) &&
        !AccountScope.UsesLocalDelivery(account.Account), "unpair disconnects LAN while keeping the remote routing boundary");
}
finally
{
    LanAgentHost.Stop();
    var tempParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    if (root.Parent?.FullName == tempParent && root.Name.StartsWith("SoulLink-RdpLanProtocol-", StringComparison.Ordinal))
        root.Delete(recursive: true);
}

static (Account Account, string Token) Configure(string user, string host)
{
    string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    var account = new Account { UserName = user, RdpHost = host, LanAgentBinding = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))) };
    App.Config.Accounts.Add(account);
    return (account, token);
}

static async Task PrimePoll((Account Account, string Token) endpoint, bool supports)
{
    using var time = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
    try
    {
        await LanAgentHost.PollAsync(endpoint.Account, endpoint.Token, time.Token, supports);
        throw new InvalidOperationException("a no-work poll unexpectedly returned a command");
    }
    catch (OperationCanceledException) when (time.IsCancellationRequested) { }
}

static async Task<JsonElement> Claim((Account Account, string Token) endpoint)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
    var response = await LanAgentHost.PollAsync(endpoint.Account, endpoint.Token, timeout.Token, supportsSelfLogoff: true);
    return JsonSerializer.SerializeToElement(response, JsonSerializerOptions.Web).GetProperty("command");
}

static void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    Console.WriteLine("PASS " + description);
}
