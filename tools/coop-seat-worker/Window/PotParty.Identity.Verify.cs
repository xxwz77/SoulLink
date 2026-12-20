using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class PotParty
{
    internal void VerifyRoleImages()
    {
        using var screens = new GameScreens();
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        Paste("search", 1500, 85);
        Paste("确认后可加入", 165, 997);
        Cv2.Rectangle(frame, new Rect(300, 172, 1470, 110), Scalar.White, -1);
        Paste("requestEnter", 1500, 210);
        using var host = new Mat(frame, SearchNameArea);
        using var member = new Mat(frame, ApplicantNameArea);
        Cv2.PutText(host, "LINK", new Point(15, 39), HersheyFonts.HersheySimplex, 1, Scalar.Black, 2);
        Cv2.PutText(member, "LINK", new Point(25, 43), HersheyFonts.HersheySimplex, 1, Scalar.White, 2);
        using var sample = new Mat(host, new Rect(7, 5, 100, 46));
        var png = sample.ToBytes(".png");
        RequireRoleName(host, png, host: true);
        RequireRoleName(member, png, host: false);
        if (FindHostSearchInput(frame) != null || FindHostResult(frame, screens, "100000001") == null ||
            FindHostResult(frame, screens, "100000002") != null)
            throw new InvalidDataException("填入 UID 后必须精确核实搜索目标，不能依赖空输入框。");
        Cv2.Rectangle(frame, new Rect(300, 300, 1470, 110), Scalar.White, -1);
        if (FindHostResult(frame, screens, "100000001") != null)
            throw new InvalidDataException("将没有申请按钮的第二张卡片误判为唯一搜索结果。");

        using var before = host.Clone();
        Cv2.PutText(host, "X", new Point(110, 39), HersheyFonts.HersheySimplex, 1, Scalar.Black, 2);
        if (SameIdentity(before, host)) throw new InvalidDataException("未发现查看资料后昵称已变化。");
        Reject(host, png, true, "pot-host-name-mismatch");
        Reject(member, host.ToBytes(".png"), false, "pot-member-name-mismatch");
        Reject(member, png[..33], false, "pot-member-name-mismatch");

        void Paste(string key, int x, int y)
        {
            var source = _templates[key];
            using var target = new Mat(frame, new Rect(x, y, source.Width, source.Height));
            source.CopyTo(target);
        }
        static void Reject(Mat crop, byte[] template, bool isHost, string code)
        {
            try { RequireRoleName(crop, template, isHost); }
            catch (NavigationFailure e) when (e.ReasonCode == code) { return; }
            throw new InvalidDataException("放行了错误的昵称截图。");
        }
    }
}
