using System;
using System.Collections.Concurrent;
using System.Globalization;

namespace SoulLink.Services;

internal static class RdpViewStatus
{
    internal sealed record Snapshot(string State, double? Fps = null, int? ReducedFps = null)
    {
        internal string Label
        {
            get
            {
                string label = State switch
                {
                    "connecting" => "连接中",
                    "normal" => "正常",
                    "paused" => "已暂停",
                    "render-paused" => "渲染暂停",
                    "reduced" => "降帧",
                    "waiting-mask" => "等待遮罩",
                    "restoring" => "画面恢复中",
                    "restore-timeout" => "画面恢复超时",
                    _ => "未连接"
                };
                if (State is ("normal" or "reduced") && Fps is double current)
                {
                    label += " · " + current.ToString("0.#", CultureInfo.CurrentCulture);
                    if (ReducedFps is int limit && current != limit)
                        label += "/" + limit.ToString(CultureInfo.CurrentCulture);
                    label += " FPS";
                }
                else if (ReducedFps is int cap)
                    label += " · " + cap.ToString(CultureInfo.CurrentCulture) + " FPS 上限";
                return label;
            }
        }
    }

    private static readonly Snapshot Disconnected = new("disconnected");
    private static readonly ConcurrentDictionary<string, Snapshot> States = new(StringComparer.Ordinal);

    internal static Snapshot Get(string accountId) =>
        States.TryGetValue(accountId, out var value) ? value : Disconnected;

    internal static void Set(string accountId, Snapshot snapshot)
    {
        if (snapshot.State == "disconnected") States.TryRemove(accountId, out _);
        else States[accountId] = snapshot;
    }
}
