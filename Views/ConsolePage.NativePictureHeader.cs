using System;
using System.Windows.Automation;
using SoulLink.Controls;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private bool RefreshNativePictureHeader(UserRow row,NativeManualCondition? selectedManual=null)
    {
        if(row.Chip is not {} chip || row.ChipDot is not {} dot ||
            !_nativeTabs.TryGetValue(row.Account.Id,out var tab) || !ReferenceEquals(tab.Row,row))return false;
        (NativeTabStatus Status,bool Ready) picture=OwnsNativeTab(tab) && tab.Live is {} live?live.ReadPictureStatus():default;
        string status=picture.Ready ? "画面连接已确认" : picture.Status.State switch
        {
            NativeTabState.RetryWaiting or NativeTabState.CheckingPeer or NativeTabState.Authenticating
                when picture.Status.PictureRecovery != NativePictureRecoveryReason.None => "正在自动恢复画面，等待新连接首帧",
            NativeTabState.CheckingPeer=>"正在核验画面连接",
            NativeTabState.Authenticating=>"等待已验证的首帧",
            NativeTabState.RetryWaiting=>"画面已断开，等待重连",
            _ when picture.Status.ReconnectRefusal is { } refusal=>refusal,
            NativeTabState.PictureRecoveryStopped=>"未能确认新画面，自动恢复已停止",
            NativeTabState.Stopped or NativeTabState.Cancelled=>"画面已断开",
            NativeTabState.PeerRejected=>"对端核验失败，画面未连接",
            _ when NativeRdpInitialNegotiation.ReadMessage(picture.Status.State) is { } negotiation => negotiation,
            NativeTabState.Connected=>"画面正在断开或不再属于当前会话",
            _=>tab.ManualPreparing?"正在核验画面连接":"画面未连接"
        };
        string keyboard=picture.Ready ? selectedManual switch
        {
            NativeManualCondition.Taken=>"；键鼠已接管",
            NativeManualCondition.Locked=>"；键鼠未接管",
            NativeManualCondition.Unlocking=>"；键鼠正在接管",
            NativeManualCondition.Unavailable=>"；键鼠未就绪",
            _=>"；键鼠状态见当前画面工具栏"
        } : string.Empty;
        var description=$"{row.Account.Caption} · {status}{keyboard}";
        dot.Foreground=UiBrush.Get(picture.Ready?"MintBrush":"TextSecondary");
        if(!string.Equals(chip.ToolTip as string,description,StringComparison.Ordinal))
        {
            chip.ToolTip=description;
            AutomationProperties.SetName(chip,description);
        }
        return true;
    }
}
