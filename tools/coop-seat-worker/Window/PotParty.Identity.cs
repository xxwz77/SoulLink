using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class PotParty
{
    // Same 1920x1080 search-card crop, text height and score as GuestTask.js.
    private static readonly Rect SearchNameArea = new(322, 181, 475, 55);
    // Omit the avatar to the left and the separate UID/metadata line below.
    private static readonly Rect ApplicantNameArea = new(665, 498, 415, 63);

    private static NavigationFailure RosterMismatch(string detail) =>
        new(detail) { ReasonCode = "pot-roster-mismatch" };

    private static bool SameIdentity(Mat first, Mat second) =>
        Cv2.Norm(first, second, NormTypes.L1) <= first.Width * first.Height * first.Channels() * 1.5;

    private static void RequireRoleName(Mat name, byte[] image, bool host)
    {
        using var gray = new Mat();
        Cv2.CvtColor(name, gray, ColorConversionCodes.BGR2GRAY);
        try
        {
            if (TextTemplate.Score(gray, image, 12, 46) >= 0.72) return;
        }
        catch (OpenCVException) { } // A corrupt configured image must never select UID-only verification.
        throw host
            ? new NavigationFailure("搜索结果与房主昵称截图不符，未申请加入。") { ReasonCode = "pot-host-name-mismatch" }
            : new NavigationFailure("申请人与队员昵称截图不符，未接受申请。") { ReasonCode = "pot-member-name-mismatch" };
    }

    private Point? FindHostResult(Mat frame, GameScreens screens, string hostUid)
    {
        if (!screens.MatchesQuery(_game, frame, hostUid) || !SingleSearchCard(frame) ||
            GameVision.Match(frame, _templates["requestEnter"], new Rect(1320, 300, 475, 670), UiThreshold) != null)
            return null;
        return GameVision.Match(frame, _templates["requestEnter"], new Rect(1470, 172, 325, 128), UiThreshold);
    }

    // Other results can lack an enabled request button. Check the card bodies as well.
    private static bool SingleSearchCard(Mat frame)
    {
        for (int row = 0; row < 6; row++)
        {
            int y = 172 + row * 128;
            double body = Mean(y + 20, 70);
            bool card = body >= 160 && body - Mean(y - 8, 5) >= 30;
            if (card != (row == 0)) return false;
        }
        return true;

        double Mean(int y, int height)
        {
            using var strip = new Mat(frame, new Rect(310, y, 210, height));
            var color = strip.Mean();
            return color.Val0 * 0.114 + color.Val1 * 0.587 + color.Val2 * 0.299;
        }
    }
}
