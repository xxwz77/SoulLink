using System;
using System.Linq;

namespace SoulLink.Views;

// Read the optional history evidence on older desktop contracts without depending on the
// member's place in the dispatch list. A missing entry report cannot identify a cause.
internal static class CoopRideAttribution
{
    private static readonly System.Reflection.PropertyInfo? Position = typeof(CoopRideHistoryMember).GetProperty("ObservedPosition");
    private static readonly System.Reflection.PropertyInfo? JoinReports = typeof(CoopRideHistoryMember).GetProperty("JoinReports");

    internal static int? Observed(CoopRideHistoryMember member) => Position?.GetValue(member) as int?;
    internal static string[] Reports(CoopRideHistoryMember member) => JoinReports?.GetValue(member) as string[] ?? [];

    internal static string? GuestFailureText(string? reason) => reason switch
    {
        "guest-start-failed" => "启动失败",
        "guest-executor-failed" => "入场前执行器失败",
        "guest-route-failed" => "入场后占位路线执行失败",
        "guest-template-unavailable" => "未能取得房主昵称截图",
        _ => null
    };

    internal static bool MissingEntry(CoopRideHistoryMember member) =>
        member.Role == "alternate" && Observed(member) == 0 &&
        !Reports(member).Any(report => report is "guest-entered" or "guest-route-failed");

    internal static (Guid? Responsible, string Summary) Describe(CoopRideHistoryItem ride)
    {
        if (ride.Outcome != "failed") return (null, "");
        if (ride.ResponsibleSeat is { } seat && seat != Guid.Empty &&
            ride.Members.FirstOrDefault(m => m.Seat == seat) is { } responsible)
            return (seat, $"已判责 · {responsible.Name}（{(responsible.Role == "main" ? "房主" : "小号")}）");

        var host = ride.Members.FirstOrDefault(m => m.Role == "main");
        if (GuestFailureText(ride.OutcomeReason) is { } failure)
        {
            var matching = ride.Members.Where(m => m.Role == "alternate" && Reports(m).Contains(ride.OutcomeReason))
                .Select(m => m.Name).ToArray();
            return (null, matching.Length switch
            {
                0 => $"小号{failure} · 未记录具体角色",
                1 => $"故障定位 · 小号 {matching[0]}（自报{failure}）",
                _ => $"多名小号自报{failure} · {string.Join("、", matching)}"
            });
        }
        if (host != null && ride.OutcomeReason is "group-failed" or "script-failed")
            return (null, $"故障来源 · 房主 {host.Name} 的任务");
        if (host != null && ride.OutcomeReason == "host-offline")
            return (null, Reports(host).Contains("host-stopped") ? $"房主 {host.Name} 上报任务中断" :
                $"房主 {host.Name} 离线或凭据到期，未收到任务停止回报");
        return (null, ride.OutcomeReason switch
        {
            "readiness-timeout" or "join-timeout" or "placeholder-timeout" => "仅凭超时无法判定责任人",
            _ => "没有足够证据判定责任人"
        });
    }
}
