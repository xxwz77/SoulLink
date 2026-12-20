using System.Diagnostics;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatTeleport
{
    private enum ChoiceStep { Observe, Select, Retry, Reject }

    private readonly record struct ChoiceRow(Point Center, string Text)
    {
        public bool Matches(ChoiceRow other) => Text == other.Text && Center.DistanceTo(other.Center) <= 3;
    }

    // Retrying a chooser row only opens details. Never retry a row that has
    // moved, disappeared or changed its text since the initial mouse-down.
    private sealed class ChoiceSequence
    {
        private ChoiceRow? _sample, _sent;
        private long _sampleAt, _sentAt;
        private bool _retried, _lost;
        internal bool Sent => _sent.HasValue;
        internal void Clicked(long at) => _sentAt = Math.Max(_sentAt, at);

        internal void Interrupt()
        {
            _sample = null;
            if (Sent) _lost = true;
        }

        internal ChoiceStep Observe(ChoiceRow row, long now)
        {
            if (_lost || _sent is { } sent && !sent.Matches(row)) return ChoiceStep.Reject;
            if (_sample is not { } sample || !sample.Matches(row))
            {
                _sample = row;
                _sampleAt = now;
                return ChoiceStep.Observe;
            }
            if (now - _sampleAt < TeleportTiming.OptionListRetryDelayMs || _retried ||
                Sent && now - _sentAt < TeleportTiming.OptionListReclickGapMs) return ChoiceStep.Observe;
            _retried = Sent;
            _sample = null;
            _sent = row;
            _sentAt = now;
            return _retried ? ChoiceStep.Retry : ChoiceStep.Select;
        }
    }

    private static bool CanConfirmDirectly(Marker hit, bool isolated, bool secondary, SeatMapLayer? layer) =>
        isolated && !secondary && layer == null && !hit.Locked && !hit.Inferred;

    // The map click has already happened. Only one branch can submit the
    // final action. Any failure after submission is owned by SendTeleportAsync.
    private async Task<string?> TryConfirmAsync(SeatTeleportPoint target, MapTransform selectionMap,
        Marker detected = default, bool isolated = false, bool secondary = false, long? pressedAt = null)
    {
        bool direct = CanConfirmDirectly(detected, isolated, secondary, target.Layer);
        var watch = Stopwatch.StartNew();
        long popupLimit = secondary || target.Layer != null
            ? TeleportTiming.ExtendedPopupTimeoutMs : TeleportTiming.BasePopupTimeoutMs;
        var menu = new ChoiceSequence();
        bool sawPanel = false, sawMenu = false;
        string reason = "点选后无法确认地图界面";
        string? priorIssue = null;
        long issueSince = 0;
        using var header = new Mat();
        Point? verified = null;

        while (watch.Elapsed < PanelBudget)
        {
            // The initial mouse hold already consumes the first panel poll.
            // Count it once. Each following poll uses the configured vision clock.
            int delay = TeleportTiming.ConfirmPollMs;
            if (pressedAt is long down)
            {
                delay -= (int)Stopwatch.GetElapsedTime(down).TotalMilliseconds;
                pressedAt = null;
            }
            await TeleportTiming.Delay(delay, ct);
            using var frame = CaptureMapFrame();
            long capturedAt = Stopwatch.GetTimestamp();
            long now = watch.ElapsedMilliseconds;
            if (frame == null)
            {
                verified = null;
                priorIssue = null;
                menu.Interrupt();
                continue;
            }

            if (PanelClose(frame) != null)
            {
                sawPanel = true;
                menu.Interrupt();
                string? issue;
                var operation = direct ? vision.FindTeleportAction(game, frame) : vision.CheckedTeleportAction(game, frame);
                if (operation is not { } action)
                    issue = detected.Locked ? "灰色锚点详情中未检测到可用的传送操作" : "已打开详情，未识别到传送操作";
                else if (vision.ConflictingPanelIcon(frame, target.Type))
                    issue = "传送详情图标与目标类型冲突";
                else
                {
                    if (direct)
                    {
                        ct.ThrowIfCancellationRequested();
                        await SendTeleportAsync(frame, action, target, selectionMap, direct, capturedAt);
                        Diagnostic?.Invoke("map-confirm-isolated");
                        return null;
                    }

                    // A title can be reused only while both the header and the
                    // action stay put. Projection, floor and halo are read anew.
                    using var title = new Mat(frame, new Rect(1430, 0, 435, 151));
                    bool same = verified is { } last && last.DistanceTo(action) <= 4 && SameHeader(header, title);
                    issue = TargetIssue(frame, target, same, selectionMap);
                    if (issue == null)
                    {
                        if (same)
                        {
                            ct.ThrowIfCancellationRequested();
                            await SendTeleportAsync(frame, action, target, selectionMap, direct, capturedAt);
                            return null;
                        }
                        title.CopyTo(header);
                        verified = action;
                        priorIssue = null;
                        reason = "传送详情未连续两帧通过核验";
                        continue;
                    }
                }
                verified = null;
                reason = issue;
                if (priorIssue != issue)
                {
                    issueSince = now;
                    priorIssue = issue;
                    continue;
                }
                int grace = detected.Locked || target.Layer != null ? TeleportTiming.ExtendedPopupTimeoutMs
                    : issue == "已打开详情，未识别到传送操作" ? TeleportTiming.NonTpDetectDelayMs
                    : TeleportTiming.BasePopupTimeoutMs;
                if (now - issueSince >= grace) break;
                continue;
            }

            verified = null;
            priorIssue = null;
            if (sawPanel)
            {
                // A fading panel is not a second opportunity to choose a row.
                reason = "传送详情已消失";
                break;
            }
            var row = vision.TeleportChoice(frame, target.Type, target.Layer != null ? true : null, out bool ambiguous);
            if (ambiguous || row != null)
            {
                if (!sawMenu)
                {
                    sawMenu = true;
                    popupLimit = Math.Max(popupLimit, now + TeleportTiming.OptionListPopupDelayMs);
                }
                direct = false;
                // Labels animate into view independently. Do not treat the
                // first visible row as unique before the list has opened.
                if (now < TeleportTiming.OptionListPopupDelayMs - TeleportTiming.OptionListRetryDelayMs) continue;
                if (ambiguous || row is not { } at ||
                    SeatVision.ReadChoiceLabel(game, frame, at, target.Type) is not { } name)
                {
                    menu.Interrupt();
                    reason = ambiguous ? "同类传送候选无法区分，调整缩放重新定位" : "未能核实传送候选名称";
                    if (now >= popupLimit) break;
                    continue;
                }
                var step = menu.Observe(new ChoiceRow(at, name), now);
                if (step == ChoiceStep.Reject)
                {
                    reason = "传送候选位置或名称发生变化";
                    break;
                }
                if (step is ChoiceStep.Select or ChoiceStep.Retry)
                {
                    ct.ThrowIfCancellationRequested();
                    Diagnostic?.Invoke("map-choice");
                    pressedAt = await ClickAsync(at.X, at.Y, step == ChoiceStep.Select
                        ? TeleportTiming.OptionListClickPreDownMs : TeleportTiming.OptionListReclickPreDownMs);
                    menu.Clicked(watch.ElapsedMilliseconds - (long)Stopwatch.GetElapsedTime(pressedAt.Value).TotalMilliseconds);
                    popupLimit = watch.ElapsedMilliseconds + TeleportTiming.OptionListAppearTimeoutMs;
                }
                else if (now >= popupLimit)
                {
                    reason = menu.Sent ? "传送候选菜单未响应，重新核对地图" : "传送候选尚未稳定";
                    break;
                }
                continue;
            }

            menu.Interrupt();
            bool canvas = CanvasSlider(frame) != null;
            if (!canvas) popupLimit = Math.Max(popupLimit, TeleportTiming.ExtendedPopupTimeoutMs);
            if (now < popupLimit) continue;
            if (canvas && menu.Sent) return "传送候选菜单已关闭";
            if (canvas && !sawMenu) return "点选后未出现传送详情";
            return reason;
        }

        if (sawPanel) await CloseSidePanelAsync();
        return reason;
    }
}
