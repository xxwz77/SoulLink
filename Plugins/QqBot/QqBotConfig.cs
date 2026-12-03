using System.Text.Json.Serialization;

namespace SoulLink.Plugins.QqBot;

[Flags]
internal enum BotPermission { None=0, Screenshot=1, Actions=2, Rdp=4, Notifications=8, FlowPictures=16 }

internal sealed record Grant(string OpenId,string TargetId,string TargetUser,BotPermission Permissions);
internal sealed record QqGroupSender(string GroupOpenId, string MemberOpenId);
internal sealed record GroupRdpGrant(string GroupOpenId, string MemberOpenId, string TargetId, string TargetUser);
internal sealed record BotTargetScope(string TargetId, string TargetUser)
{
    internal bool Matches(string id, string user) => TargetId == id &&
        string.Equals(TargetUser, user, StringComparison.OrdinalIgnoreCase);
}

internal sealed record NotificationBinding(QqDestination Recipient,string AccountFilter)
{
    internal bool Matches(string account) => AccountFilter.Length == 0 ||
        string.Equals(AccountFilter,account,StringComparison.OrdinalIgnoreCase);
}

internal sealed record QqFlowRecipients(QqDestination[] Text, string[] Images);

internal sealed record BotConfig(string AppId,string Secret,int Port,Grant[] Grants,
    bool? WebhookEnabled = null, NotificationBinding[]? Notifications = null,
    bool GroupCommandsEnabled = false, GroupRdpGrant[]? GroupRdpGrants = null,
    string? Nickname = null, BotTargetScope? Scope = null)
{
    [JsonIgnore] public bool ReceivesCommands => WebhookEnabled != false;
    [JsonIgnore] public bool UsesWebhook => ReceivesCommands || GroupCommandsEnabled;
    [JsonIgnore] public NotificationBinding[] Bindings => Notifications ?? [];
    [JsonIgnore] public GroupRdpGrant[] GroupGrants => GroupRdpGrants ?? [];

    internal bool AllowsTarget(string id, string user) => Scope?.Matches(id, user) ?? true;

    internal bool AllowsGroup(QqGroupSender sender) => GroupCommandsEnabled &&
        QqTransport.ValidOpenId(sender.GroupOpenId) && QqTransport.ValidOpenId(sender.MemberOpenId) &&
        Bindings.Any(binding => binding.Recipient.Kind == QqDestinationKind.Group &&
            binding.Recipient.OpenId == sender.GroupOpenId);

    internal bool HasGroupRdpPermission(QqGroupSender sender, string targetId, string targetUser) =>
        AllowsGroup(sender) && AllowsTarget(targetId, targetUser) && GroupGrants.Any(grant =>
            grant.GroupOpenId == sender.GroupOpenId && grant.MemberOpenId == sender.MemberOpenId &&
            grant.TargetId == targetId && string.Equals(grant.TargetUser, targetUser, StringComparison.OrdinalIgnoreCase));

    internal QqFlowRecipients FlowRecipients(string id, string user, bool text, bool images)
    {
        if (!AllowsTarget(id, user)) return new([], []);
        var grants = ReceivesCommands
            ? Grants.Where(g => g.TargetId == id &&
                string.Equals(g.TargetUser, user, StringComparison.OrdinalIgnoreCase)).ToArray()
            : [];
        var textRecipients = text
            ? Bindings.Where(binding => binding.Matches(user)).Select(binding => binding.Recipient)
                .Concat(grants.Where(g => g.Permissions.HasFlag(BotPermission.Notifications))
                    .Select(g => new QqDestination(QqDestinationKind.Personal, g.OpenId)))
                .Where(recipient => recipient.IsValid).Distinct().ToArray()
            : [];
        var pictureRecipients = images
            ? grants.Where(g => g.Permissions.HasFlag(BotPermission.FlowPictures) && QqTransport.ValidOpenId(g.OpenId))
                .Select(g => g.OpenId).Distinct().ToArray()
            : [];
        return new(textRecipients, pictureRecipients);
    }
}
