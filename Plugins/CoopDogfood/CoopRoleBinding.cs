using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed record CoopRoleBinding(CoopWaitRoomSeat Seat, CoopRoleSettings Settings)
{
    internal static CoopRoleBinding? Find(CoopPresenceAccess access, string uid)
    {
        foreach (var seat in access.ConfiguredSeats())
            if (access.ReadRoleSettings(seat.Selection) is { } saved && saved.Uid == uid)
                return new(seat, saved);
        return null;
    }

    // LocalAccounts filters out hidden and remote accounts. Only the full desktop
    // configuration can tell us that a previous connection has actually gone away.
    internal bool CanRecover => string.IsNullOrEmpty(Settings.LocalAccountId) ||
        !App.IsCoopClient &&
        !string.Equals(Settings.LocalAccountId, PrimarySessionRemote.AccountId, StringComparison.OrdinalIgnoreCase) &&
        App.Config.Accounts?.All(account => !string.Equals(account?.Id, Settings.LocalAccountId, StringComparison.OrdinalIgnoreCase)) == true;

    internal Task RebindAsync(CoopPresenceAccess access, CoopRoleSettings target, byte[]? image, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!CanRecover || target.Uid != Settings.Uid || !access.IsAuthorized(Seat.Selection) ||
            access.ReadRoleSettings(Seat.Selection) != Settings)
            throw new InvalidOperationException("角色绑定已变化，请重新核对会话。");
        if (string.IsNullOrWhiteSpace(target.LocalAccountId) ||
            CoopRideLaunch.LocalAccounts().Count(account => account.Id == target.LocalAccountId) != 1)
            throw new InvalidOperationException("本机会话已变化，请重新选择。");
        if (image == null && access.ReadRoleImage(Seat.Selection) == null)
            throw new ArgumentException("原昵称截图缺失，请添加自己的游戏昵称截图。");
        return access.UpdateRoleSettingsAsync(Seat.Selection, target.LocalAccountId, target.GroupName,
            requeue: false, cutoff: null, target.SoloGroupName, ct, image, target.StandbyGroupName,
            target.Main, (target.Name, target.Uid));
    }
}
