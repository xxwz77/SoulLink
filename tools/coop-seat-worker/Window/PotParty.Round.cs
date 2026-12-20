using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class PotParty
{
    private static readonly Rect AccountUidArea = new(1490, 1012, 430, 68);
    private static readonly Rect JoinButtonArea = new(1040, 400, 850, 350);
    private static readonly Rect JoinIdentityArea = new(560, 498, 520, 63);
    private static readonly Rect JoinMetadataArea = new(665, 566, 430, 43);
    private static readonly Rect JoinCountdownArea = new(565, 387, 790, 100);
    private static readonly Point ApplicantAvatar = new(615, 533);
    private PartyRound? _round;

    private sealed record PartyRound(string Self, string Host, HashSet<string> Members);

    internal async Task VerifyRoundAccountAsync(string uid, CancellationToken ct, TimeSpan? limit = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsUid(uid)) throw new ArgumentException("盗罐原神 UID 无效。", nameof(uid));
        string? previous = null;
        bool sawWorld = false;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < (limit ?? PartyUiWait))
        {
            ct.ThrowIfCancellationRequested();
            using var frame = GameVision.CaptureIfAvailable(_game);
            string? current = null;
            if (frame is not null && IsMain(frame))
            {
                sawWorld = true;
                var uids = ReadUids(frame, AccountUidArea);
                // White digits on sand or snow can merge with the background.
                // Only retry a missing reading, never override a conflicting ID.
                if (uids.Count == 0 && frame.Type() == MatType.CV_8UC3 &&
                    frame.Width >= AccountUidArea.Right && frame.Height >= AccountUidArea.Bottom)
                {
                    using var strip = new Mat(frame, AccountUidArea);
                    using var mask = new Mat();
                    using var contrast = new Mat();
                    Cv2.InRange(strip, Scalar.All(221), Scalar.All(255), mask);
                    Cv2.CvtColor(mask, contrast, ColorConversionCodes.GRAY2BGR);
                    uids = ReadUids(contrast, new Rect(0, 0, contrast.Width, contrast.Height));
                }
                if (uids.Count == 1) current = uids.Single();
            }
            if (current is not null && current == previous)
            {
                if (current != uid) throw new NavigationFailure("当前原神 UID 与本轮派单账号不符");
                return;
            }
            previous = current;
            await Task.Delay(350, ct);
        }
        throw new NavigationFailure(sawWorld ? "未能核实原神右下角 UID，请确认 UID 可见" : "等待原神主界面超时，请返回世界画面");
    }

    private Point? FindJoinRequest(Mat frame) => GameVision.Match(frame, PartyAsset("allowEnter"),
        JoinButtonArea, 0.91);

    private string? JoinCardUid(Mat frame)
    {
        // This field is below the player-controlled nickname and separate from the accept button.
        var lines = ReadLines(frame, JoinMetadataArea).Select(line =>
            string.Concat(line.Select(word => word.Text)).Normalize(NormalizationForm.FormKC)).ToArray();
        var ids = lines.Select(line => Regex.Match(line, @"\AUID:(?<uid>[0-9]{9,10})\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).Where(match => match.Success).ToArray();
        return ids.Length == 1 ? ids[0].Groups["uid"].Value : null;
    }

    private int? JoinSeconds(Mat frame)
    {
        string text = string.Concat(_game.ReadText(frame, JoinCountdownArea).Select(word => word.Text))
            .Normalize(NormalizationForm.FormKC);
        var matches = Regex.Matches(text, @"(?<![0-9])(10|[1-9])秒");
        return matches.Count == 1 ? int.Parse(matches[0].Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    private async Task<(string Uid, bool FromCard, int? Seconds)?> ReadApplicantAsync(Mat frame,
        Point request, CancellationToken ct)
    {
        if (JoinCardUid(frame) is { } cardUid) return (cardUid, true, null);

        // If the game exposes a profile from the request, the original request must still be live on return.
        if (JoinSeconds(frame) is not >= 4) return null;
        var uid = await ReadProfileUidAsync(ApplicantAvatar, ct, allowDirectProfile: true, wait: TimeSpan.FromSeconds(3))
            .ConfigureAwait(false);
        if (uid is null) return null;
        using var returned = GameVision.CaptureIfAvailable(_game, fresh: true);
        if (returned is null || !SameJoinRequest(frame, returned, request) || JoinSeconds(returned) is not { } remaining
            || remaining < 1 || remaining > JoinSeconds(frame) || JoinCardUid(returned) is { } shown && shown != uid)
            return null;
        return (uid, false, remaining);
    }

    private bool ConfirmApplicant(Mat frame, (string Uid, bool FromCard, int? Seconds) applicant)
    {
        string? shown = JoinCardUid(frame);
        if (applicant.FromCard) return shown == applicant.Uid;
        return (shown == null || shown == applicant.Uid) &&
            JoinSeconds(frame) is { } seconds && seconds >= 1 && seconds <= applicant.Seconds;
    }

    private bool SameJoinRequest(Mat before, Mat after, Point request)
    {
        if (FindJoinRequest(after) != request) return false;
        using var first = new Mat(before, JoinIdentityArea);
        using var second = new Mat(after, JoinIdentityArea);
        return SameIdentity(first, second);
    }

    internal async Task EndRoundAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using (var frame = GameVision.CaptureIfAvailable(_game))
        {
            if (frame is not null && FindJoinRequest(frame) is { } request)
            {
                await Task.Delay(450, ct);
                using var verified = GameVision.CaptureIfAvailable(_game);
                if (verified is not null && SameJoinRequest(frame, verified, request))
                {
                    ct.ThrowIfCancellationRequested();
                    _game.Press("Escape");
                }
            }
        }
        await _game.ReturnMainAsync(ct, CoopExitWait);

        for (int i = 0; i < 4; ++i)
        {
            int player = await VerifyWorldAsync(ct, CoopExitWait);
            if (player == 0)
            {
                _round = null;
                return;
            }

            var round = _round ?? throw new NavigationFailure("缺少已绑定的盗罐联机名单");
            bool host = round.Self == round.Host;
            if (host != (player == 1)) throw new NavigationFailure("原神联机身份与本轮派单不符");
            await VerifyRoundAccountAsync(round.Self, ct, CoopExitWait);
            if (!host)
            {
                await LeaveAssignedHostAsync(round.Host, ct);
                _round = null;
                return;
            }

            // Peers may leave as the round ends. Verify the current subset before selecting Return to Single Player.
            if (await ReadRosterAsync(round, player, panelOpen: true, ct) is null)
                continue;
            await ExitCoopAsync(host: true, ct, panelOpen: true, recheck: async (watch, token) =>
            {
                if (await ReadRosterAsync(round, player, panelOpen: true, token, recheckWatch: watch) is null)
                    throw new NavigationFailure("未能重新核实本轮名单，未退出队伍");
            });
            _round = null;
            return;
        }
        throw new NavigationFailure("无法核实本轮名单或返回单人世界");
    }
}
