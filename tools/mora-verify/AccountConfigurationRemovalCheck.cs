using System;
using System.Linq;
using System.Text.Json;
using SoulLink.Models;
using SoulLink.Services;

internal static class AccountConfigurationRemovalCheck
{
    static void Check(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    static ActionItem ActionFor(string id, string owner)
        => new() { Id = id, Name = "Same action name", AccountId = owner };

    internal static void Run()
    {
        var local = new Account { Id = "local", UserName = "tester", DisplayName = "Same name" };
        var remote = new Account { Id = "remote", UserName = "TESTER", RdpHost = "remote.invalid", DisplayName = local.DisplayName };
        var sameCaption = new Account { Id = "other", UserName = "tester2", DisplayName = local.DisplayName };
        var paired = new Account { Id = "paired", UserName = "paired", RdpUserName = "tester", LanAgentBinding = "fixture" };
        var otherDomain = new Account { Id = "domain", UserName = "another-domain", RdpUserName = @"EXAMPLE\tester" };
        var localAlias = new Account { Id = "alias", UserName = "alias", RdpUserName = @".\tester" };
        var cfg = new AppConfig();
        cfg.Accounts.AddRange([local, remote, sameCaption, paired, otherDomain, localAlias]);
        Check(AccountConfigurationRemoval.LocalWindowsAccounts(cfg, "TeStEr").SequenceEqual([local, localAlias]),
            "Windows deletion must use an exact local endpoint and local login");
        cfg.Accounts.Remove(localAlias);
        var ownerAction = ActionFor("local-act", local.Id);
        var otherAction = ActionFor("remote-act", remote.Id);
        var sharedBatch = new ActionItem { Id = "batch", AccountId = local.Id, Steps = [ownerAction, otherAction] };
        var localBatch = new ActionItem { Id = "local-batch", Steps = [ownerAction] };
        var primaryAction = ActionFor("primary", "primary-session");
        cfg.Actions = [ownerAction, otherAction, sharedBatch, localBatch, primaryAction];
        var sharedProfile = new AutomationProfile
        {
            AccountIds = [local.Id, remote.Id], ActionIds = [ownerAction.Id, otherAction.Id], Enabled = true
        };
        var localProfile = new AutomationProfile { AccountIds = [local.Id], ActionIds = [ownerAction.Id] };
        var emptyAfterRemoval = new AutomationProfile { AccountIds = [remote.Id], ActionIds = [ownerAction.Id], Enabled = true };
        var unboundProfile = new AutomationProfile();
        cfg.AutomationProfiles = [sharedProfile, localProfile, emptyAfterRemoval, unboundProfile];
        var reference = new FlowNode { Type = FlowNodeType.ActRunAction };
        reference.Set("actionId", ownerAction.Id);
        reference.Set("user", "tester");
        var sharedTarget = new FlowNode { Type = FlowNodeType.ActStopBgi };
        sharedTarget.Set("user", "tester");
        var remoteFlow = new AutomationFlow { AccountId = remote.Id, Nodes = [reference, sharedTarget] };
        cfg.Automations = [new AutomationFlow { AccountId = local.Id }, remoteFlow];
        cfg.Settings = new AppSettings
        {
            AutoConnectAccountIds = [local.Id, remote.Id],
            RemoteControlAccountIds = [local.Id, remote.Id],
            RecordAccountIds = [local.Id, remote.Id],
            RdpViewOrder = [local.Id, remote.Id],
            SessionSlimEdgeAccounts = new() { [local.Id] = true, [remote.Id] = true },
            BgiPaths = new() { ["TESTER"] = "shared", ["tester2"] = "other" },
            BgiKnownPaths = new() { ["tester"] = ["shared"], ["tester2"] = ["other"] },
            BgiPinnedUsers = ["tester", "tester2"],
            BgiUpdateUserVisibility = new() { ["TESTER"] = false, ["tester2"] = true },
            DepartCloseGenshin = new() { ["tester"] = true, ["tester2"] = true },
            BgiUpdateDeselectedUsers = ["tester", "tester2"],
            MiyousheRegionalSignAccounts = new() { ["CN:Tester"] = true, ["os:TESTER"] = true, ["cn:tester2"] = false },
            MiyousheExcludedTasks = ["Tester|sign", "tester2|sign", "TesterAlt|sign", "tester"]
        };
        string originalSettings = JsonSerializer.Serialize(cfg.Settings);
        local.DisplayName = "Renamed";
        local.UserName = "temporary-name";
        local.UserName = "tester";
        Check(JsonSerializer.Serialize(cfg.Settings) == originalSettings && cfg.Actions.Count == 5
            && cfg.AutomationProfiles.Count == 4 && cfg.PendingAccountHistoryDeletes.Count == 0,
            "Renaming never invokes the removal cleanup");
        Check(AccountConfigurationRemoval.Detach(cfg, local), "Remove explicit account");
        Check(cfg.Actions.Count == 5 && cfg.AutomationProfiles.Count == 4 && cfg.PendingAccountHistoryDeletes.Count == 0,
            "Removal alone does not authorize purging data");
        AccountConfigurationRemoval.Purge(cfg, [local.Id], [local.UserName]);
        Check(cfg.Accounts.Contains(remote) && cfg.Accounts.Contains(sameCaption), "Protect unrelated same-name accounts");
        Check(cfg.Actions.SequenceEqual([otherAction, sharedBatch, primaryAction]) && sharedBatch.Steps.SequenceEqual([otherAction])
            && sharedBatch.AccountId == "",
            "Remove dedicated actions and prune only the deleted account's batch steps");
        Check(cfg.Automations.SequenceEqual([remoteFlow]) && !remoteFlow.Enabled && remoteFlow.Paused
            && reference.Get("actionId") == "" && reference.Get("user") == "tester" && sharedTarget.Get("user") == "tester",
            "Preserve the shared graph and disable ambiguous cross-account references");
        Check(cfg.AutomationProfiles.SequenceEqual([sharedProfile, emptyAfterRemoval, unboundProfile])
            && sharedProfile.AccountIds.SequenceEqual([remote.Id]) && sharedProfile.ActionIds.SequenceEqual([otherAction.Id])
            && sharedProfile.Enabled && !emptyAfterRemoval.Enabled && emptyAfterRemoval.ActionIds.Count == 0,
            "Prune one-dragon references while retaining usable shared configuration");
        Check(cfg.Settings.RemoteControlAccountIds!.SequenceEqual([remote.Id])
            && cfg.Settings.AutoConnectAccountIds.SequenceEqual([remote.Id])
            && cfg.Settings.RecordAccountIds.SequenceEqual([remote.Id])
            && cfg.Settings.RdpViewOrder.SequenceEqual([remote.Id])
            && cfg.Settings.SessionSlimEdgeAccounts.Keys.SequenceEqual([remote.Id]), "Remove ID-scoped settings");
        Check(cfg.Settings.BgiPaths.Count == 2 && cfg.Settings.MiyousheRegionalSignAccounts.Count == 3
            && cfg.Settings.MiyousheExcludedTasks.Count == 4 && cfg.PendingAccountHistoryDeletes.Count == 0
            && cfg.PendingAccountCredentialDeletes.Count == 0, "Name-scoped settings and history are shared");
        Check(!AccountConfigurationRemoval.Detach(cfg, local), "Stale account removal is idempotent");
        cfg.Accounts.Remove(paired);
        cfg.Accounts.Remove(otherDomain);
        Check(AccountConfigurationRemoval.Detach(cfg, remote), "Remove last matching configured account");
        AccountConfigurationRemoval.Purge(cfg, [remote.Id], [remote.UserName]);
        Check(cfg.PendingAccountHistoryDeletes.SequenceEqual(["TESTER"]) && cfg.PendingAccountCredentialDeletes.SequenceEqual(["TESTER"])
            && cfg.Settings.BgiPaths.Keys.SequenceEqual(["tester2"])
            && cfg.Settings.BgiKnownPaths.Keys.SequenceEqual(["tester2"]) && cfg.Settings.BgiPinnedUsers.SequenceEqual(["tester2"])
            && cfg.Settings.BgiUpdateDeselectedUsers.SequenceEqual(["tester2"])
            && cfg.Settings.BgiUpdateUserVisibility.Keys.SequenceEqual(["tester2"])
            && cfg.Settings.DepartCloseGenshin.Keys.SequenceEqual(["tester2"])
            && cfg.Settings.MiyousheRegionalSignAccounts.Keys.SequenceEqual(["cn:tester2"])
            && cfg.Settings.MiyousheExcludedTasks.SetEquals(["tester2|sign", "TesterAlt|sign", "tester"]),
            "Clean last owner's exact legacy name keys");
        cfg.PendingAccountHistoryDeletes.Add("tester2");
        cfg.PendingAccountCredentialDeletes.Add("tester2");
        Check(AccountConfigurationRemoval.Detach(cfg, sameCaption)
            && cfg.PendingAccountHistoryDeletes.SequenceEqual(["TESTER"]) && cfg.PendingAccountCredentialDeletes.SequenceEqual(["TESTER"]),
            "Preserving history and credentials cancels an earlier request for the same name");

        var duplicateId = new Account { Id = "dup", UserName = "dup1" };
        var duplicateSurvivor = new Account { Id = "dup", UserName = "dup2" };
        cfg.Accounts = [duplicateId, duplicateSurvivor];
        var ambiguousAction = ActionFor("dup-action", "dup");
        cfg.Actions.Add(ambiguousAction);
        Check(AccountConfigurationRemoval.Detach(cfg, duplicateId) && cfg.Actions.Contains(ambiguousAction),
            "Retain ID-scoped data when another record shares that ID");
    }
}
