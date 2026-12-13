using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Use the icon interiors below the notification badges. The world itself can move.
internal sealed class GameHud : IDisposable
{
    private readonly Mat _paimon = GameVision.Load("RecognitionObject", "MainUI.png");
    private readonly Mat _character = GameVision.Load("RecognitionObject", "CharacterHud.png");
    private readonly Mat _revive = GameVision.Load("RecognitionObject", "revive.png");
    private readonly Mat _wide = GameVision.Load("RecognitionObject", "ReviveWide.png");
    private readonly Mat _confirm = GameVision.Load("RecognitionObject", "btn_white_confirm.png");

    internal bool Visible(Mat frame)
    {
        var left = GameVision.Match(frame, _paimon, new(0, 0, 105, 100), 0.72, out var score);
        if (left is not { } icon || !Lit(frame, icon, _paimon)) return false;
        // On a bright sky the white silhouette can lose contrast. Only a strong
        // Paimon match may stand alone. Never accept the right icon by itself.
        var right = GameVision.Match(frame, _character, new(1800, 20, 100, 72), 0.68);
        if ((right is not { } head || !Lit(frame, head, _character)) && score < 0.87) return false;
        return GameVision.Match(frame, _confirm, Revival.ConfirmGlyph, 0.88) is null &&
               GameVision.Match(frame, _revive, Revival.ButtonArea, 0.93) is null &&
               GameVision.Match(frame, _wide, Revival.ButtonArea, 0.93) is null;
    }

    // Normalized correlation alone still matches both icons under a dark death overlay.
    private static bool Lit(Mat frame, Point center, Mat icon)
    {
        using var crop = new Mat(frame, new Rect(center.X - icon.Width / 2, center.Y - icon.Height / 2, icon.Width, icon.Height));
        using var white = new Mat();
        Cv2.InRange(crop, Scalar.All(195), Scalar.All(255), white);
        return Cv2.CountNonZero(white) >= icon.Width * icon.Height / 6;
    }

    public void Dispose()
    {
        _paimon.Dispose();
        _character.Dispose();
        _revive.Dispose();
        _wide.Dispose();
        _confirm.Dispose();
    }
}
