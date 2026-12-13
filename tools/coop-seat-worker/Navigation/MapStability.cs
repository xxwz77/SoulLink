using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Compare against the start of the streak, so a slow pan cannot accumulate unnoticed.
internal sealed class MapStability : IDisposable
{
    private readonly Mat _baseline = new();
    private readonly Mat _small = new();
    private readonly Mat _gray = new();
    private readonly Mat _delta = new();
    private int _slider;
    private int _samples;

    internal void Reset() => _samples = 0;

    internal bool Observe(Mat frame, int slider)
    {
        // Exclude the quest list, side panels, slider and bottom status bar.
        using var terrain = new Mat(frame, new Rect(416, 120, 992, 832));
        Cv2.Resize(terrain, _small, new Size(248, 208), interpolation: InterpolationFlags.Area);
        Cv2.CvtColor(_small, _gray, ColorConversionCodes.BGR2GRAY);
        if (_samples > 0 && Math.Abs(slider - _slider) <= 1)
        {
            Cv2.Absdiff(_gray, _baseline, _delta);
            Cv2.Threshold(_delta, _delta, 10, 255, ThresholdTypes.Binary);
            if (Cv2.CountNonZero(_delta) <= _delta.Total() / 100)
                return ++_samples >= 3;
        }
        _gray.CopyTo(_baseline);
        _slider = slider;
        _samples = 1;
        return false;
    }

    public void Dispose()
    {
        _baseline.Dispose();
        _small.Dispose();
        _gray.Dispose();
        _delta.Dispose();
    }
}
