using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal record OcrWord(string Text, int X, int Y, int Width, int Height);

internal interface IGameFrame
{
    Mat Capture();
    IReadOnlyList<OcrWord> ReadText(Mat bgr, Rect area);
}
