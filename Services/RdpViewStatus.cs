using System;
using System.Collections.Concurrent;
using System.Globalization;

namespace SoulLink.Services;

internal static class RdpViewStatus
{
    internal sealed record Snapshot(string State, double? Fps = null, int? ReducedFps = null)
    {
        internal string? PresentationLabel { get; init; }
        internal string DesktopLabel => PresentationLabel ?? Label;

        internal string Label
        {
            get
            {
                string label = State switch
                {
                    "connecting" => "连接中",
                    "connected" => "已连接",
                    "native-manual" => "SoulLink RDP 未自动连接",
                    "normal" => "正常",
                    "paused" or "rdp-frozen" => "RDP 已暂停",
                    "remote-pause-requested" => "已发送停传请求",
                    "remote-pause-verifying" => "等待停传核验",
                    "remote-pause-failed" => "停传请求失败",
                    "local-frozen" => "本地画面已冻结",
                    "waiting-frame" => "等待首帧",
                    "pausing" => "正在暂停",
                    "freezing" => "等待冻结",
                    "render-paused" => "渲染暂停",
                    "reduced" => "降帧",
                    "waiting-mask" => "等待遮罩",
                    "restoring" => "画面恢复中",
                    "recovering-picture" => "正在自动恢复画面",
                    "restore-timeout" => "画面恢复超时",
                    _ => "未连接"
                };
                if (State == "reduced" && ReducedFps is > 0)
                    label += " · " + ReducedFps.Value.ToString(CultureInfo.CurrentCulture) + " FPS";
                return label;
            }
        }
    }

    private static readonly Snapshot Disconnected = new("disconnected");
    private static readonly ConcurrentDictionary<string, Snapshot> States = new(StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, Func<Snapshot>> NativeConnections = new(StringComparer.Ordinal);

    internal static void AttachNative(string accountId, Func<Snapshot> read) => NativeConnections[accountId] = read;

    internal static void DetachNative(string accountId, Func<Snapshot> read) =>
        NativeConnections.TryRemove(new System.Collections.Generic.KeyValuePair<string, Func<Snapshot>>(accountId, read));

    internal static Snapshot Get(string accountId) =>
        NativeConnections.TryGetValue(accountId, out var read) ? read() :
        States.TryGetValue(accountId, out var value) ? value : Disconnected;

    internal static void Set(string accountId, Snapshot snapshot)
    {
        if (snapshot.State == "disconnected") States.TryRemove(accountId, out _);
        else States[accountId] = snapshot;
    }
}
