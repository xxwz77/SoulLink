using System.Text.Json.Serialization;

namespace SoulLink.Plugins.QqBot;

[Flags]
internal enum BotPermission { None=0, Screenshot=1, Actions=2, Rdp=4, Notifications=8, FlowPictures=16 }

internal sealed record Grant(string OpenId,string TargetId,string TargetUser,BotPermission Permissions);
internal sealed record QqGroupSender(string GroupOpenId, string MemberOpenId)
{
    internal bool IsValid => QqTransport.ValidOpenId(GroupOpenId) && QqTransport.ValidOpenId(MemberOpenId);
}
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
    string? Nickname = null, BotTargetScope? Scope = null,
    string[]? PrivateManagers = null, QqGroupSender[]? GroupManagers = null)
{
    [JsonIgnore] public bool ReceivesCommands => WebhookEnabled != false;
    [JsonIgnore] public bool ReceivesMessages => ReceivesCommands || GroupCommandsEnabled;
    [JsonIgnore] public bool UsesWebhook => Port != 0 && ReceivesMessages;
    [JsonIgnore] public NotificationBinding[] Bindings => Notifications ?? [];
    [JsonIgnore] public GroupRdpGrant[] GroupGrants => GroupRdpGrants ?? [];

    internal bool AllowsTarget(string id, string user) => Scope?.Matches(id, user) ?? true;

    internal bool IsPrivateManager(string openId) => PrivateManagers?.Contains(openId, StringComparer.Ordinal) == true &&
        IsBoundPrivateRecipient(openId);

    private bool IsBoundPrivateRecipient(string openId) => QqTransport.ValidOpenId(openId) &&
        Bindings.Any(binding => binding.Recipient.Kind == QqDestinationKind.Personal && binding.Recipient.OpenId == openId);

    internal bool HasLegacyPrivatePermission(string openId, string id, string user, BotPermission permission) =>
        ReceivesCommands && Grants.Any(grant => grant.OpenId == openId && grant.TargetId == id &&
            string.Equals(grant.TargetUser, user, StringComparison.OrdinalIgnoreCase) && grant.Permissions.HasFlag(permission));

    internal bool AcceptsGroupMessage(QqGroupSender sender, string text) =>
        QqCommandText.IsPublicRequest(text) ? GroupCommandsEnabled && sender.IsValid : AllowsGroup(sender);

    internal bool AllowsGroup(QqGroupSender sender) => GroupCommandsEnabled && sender.IsValid &&
        Bindings.Any(binding => binding.Recipient.Kind == QqDestinationKind.Group &&
            binding.Recipient.OpenId == sender.GroupOpenId);

    internal bool HasGroupRdpPermission(QqGroupSender sender, string targetId, string targetUser) =>
        AllowsGroup(sender) && AllowsTarget(targetId, targetUser) && (GroupManagers?.Contains(sender) == true || GroupGrants.Any(grant =>
            grant.GroupOpenId == sender.GroupOpenId && grant.MemberOpenId == sender.MemberOpenId &&
            grant.TargetId == targetId && string.Equals(grant.TargetUser, targetUser, StringComparison.OrdinalIgnoreCase)));

    internal bool AllowsNotification(QqDestination recipient, string? id, string user) =>
        recipient.IsValid && (id == null ? Scope == null : AllowsTarget(id, user)) &&
        (HasMatchingBinding(recipient, user) || id != null && recipient.Kind == QqDestinationKind.Personal &&
            HasLegacyPrivatePermission(recipient.OpenId, id, user, BotPermission.Notifications));

    internal bool AllowsFlowPicture(string openId, string id, string user) =>
        ReceivesCommands && QqTransport.ValidOpenId(openId) && AllowsTarget(id, user) &&
        (PrivateManagers?.Contains(openId, StringComparer.Ordinal) == true &&
            HasMatchingBinding(new(QqDestinationKind.Personal, openId), user) ||
            HasLegacyPrivatePermission(openId, id, user, BotPermission.FlowPictures));

    private bool HasMatchingBinding(QqDestination recipient, string user) =>
        Bindings.Any(binding => binding.Recipient == recipient && binding.Matches(user));

    internal QqFlowRecipients FlowRecipients(string? id, string user, bool text, bool images)
    {
        var textRecipients = text
            ? Bindings.Select(binding => binding.Recipient)
                .Concat(Grants.Select(grant => new QqDestination(QqDestinationKind.Personal, grant.OpenId)))
                .Distinct().Where(recipient => AllowsNotification(recipient, id, user)).ToArray()
            : [];
        var pictureRecipients = images && id != null
            ? Grants.Select(grant => grant.OpenId).Concat(PrivateManagers ?? []).Distinct(StringComparer.Ordinal)
                .Where(openId => AllowsFlowPicture(openId, id, user)).ToArray()
            : [];
        return new(textRecipients, pictureRecipients);
    }
}
