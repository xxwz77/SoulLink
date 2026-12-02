using System.Text.Json.Serialization;

namespace SoulLink.Plugins.QqBot;

[Flags]
internal enum BotPermission { None=0, Screenshot=1, Actions=2, Rdp=4, Notifications=8, FlowPictures=16 }

internal sealed record Grant(string OpenId,string TargetId,string TargetUser,BotPermission Permissions);

internal sealed record NotificationBinding(QqDestination Recipient,string AccountFilter)
{
    internal bool Matches(string account) => AccountFilter.Length == 0 ||
        string.Equals(AccountFilter,account,StringComparison.OrdinalIgnoreCase);
}

internal sealed record BotConfig(string AppId,string Secret,int Port,Grant[] Grants,
    bool? WebhookEnabled = null, NotificationBinding[]? Notifications = null)
{
    [JsonIgnore] public bool ReceivesCommands => WebhookEnabled != false;
    [JsonIgnore] public NotificationBinding[] Bindings => Notifications ?? [];
}
