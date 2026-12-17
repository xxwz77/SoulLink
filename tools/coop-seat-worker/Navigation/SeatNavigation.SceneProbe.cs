#if SOLO_MAP_REPLAY
using OpenCvSharp;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    // Offline only. Compare two environment strips, excluding the HUD,
    // minimap and actor. Flow never proves a world position or a pickup.
    internal static int ProbeScene(string root)
    {
        Cv2.SetNumThreads(2);
        using var vision = new SeatVision(AppContext.BaseDirectory);
        var name = new Regex(@"^(\d{6}-\d{3})_route-file_node-(\d+)_.*_x-?[\d.]+_y-?[\d.]+_",
            RegexOptions.CultureInvariant);
        foreach (string dir in Directory.EnumerateDirectories(root).Order())
        {
            using var prior = new Mat();
            int node = -1;
            double? heading = null;
            TimeSpan last = default;
            foreach (string file in Directory.EnumerateFiles(dir).Order())
            {
                var match = name.Match(Path.GetFileName(file));
                if (!match.Success || Path.GetExtension(file) is not (".jpg" or ".png")) continue;
                int current = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                var time = DateTime.ParseExact(match.Groups[1].Value, "HHmmss-fff",
                    CultureInfo.InvariantCulture).TimeOfDay;
                using var frame = Cv2.ImDecode(File.ReadAllBytes(file), ImreadModes.Color);
                if (frame.Width != 1920 || frame.Height != 1080 || !vision.IsMain(frame))
                {
                    node = -1;
                    continue;
                }
                var camera = SeatCameraSector.Heading(frame);
                using var crop = new Mat(frame, new Rect(320,324,1280,432));
                using var small = new Mat();
                Cv2.Resize(crop, small, new Size(320,108), 0, 0, InterpolationFlags.Area);
                var elapsed = (time-last).TotalMilliseconds;
                if (node == current && elapsed is > 0 and <= 650)
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    string result = camera is double h && heading is double prev &&
                        Math.Abs(SeatVision.AngleDifference(h,prev)) <= 3
                        ? CompareScene(prior, small) : "camera-uncertain";
                    Console.WriteLine(JsonSerializer.Serialize(new { run = Path.GetFileName(dir), node,
                        elapsed, result, analysisMs = watch.Elapsed.TotalMilliseconds }));
                }
                small.CopyTo(prior);
                heading = camera;
                node = current;
                last = time;
            }
        }
        return 0;
    }

    private static string CompareScene(Mat prior, Mat current)
    {
        using var first = new Mat();
        using var second = new Mat();
        Cv2.CvtColor(prior, first, ColorConversionCodes.BGR2GRAY);
        Cv2.CvtColor(current, second, ColorConversionCodes.BGR2GRAY);
        using var mask = new Mat(first.Size(), MatType.CV_8UC1, Scalar.Black);
        foreach (int x in new[] { 8, 216 })
            Cv2.Rectangle(mask, new Rect(x,8,96,92), Scalar.White, -1);
        var points = Cv2.GoodFeaturesToTrack(first, 96, .02, 6, mask, 3, false, .04);
        if (points.Length < 16) return "low-texture";
        Point2f[] moved = [], back = [];
        Cv2.CalcOpticalFlowPyrLK(first,second,points,ref moved,out var valid,out var errors,new Size(13,13),2);
        Cv2.CalcOpticalFlowPyrLK(second,first,moved,ref back,out var reverse,out var residual,new Size(13,13),2);
        int[] count = [0,0], still = [0,0], motion = [0,0];
        for (int i=0; i<points.Length; i++)
        {
            var p = moved[i];
            if (valid[i] == 0 || reverse[i] == 0 || errors[i] > 12 || residual[i] > 12 ||
                points[i].DistanceTo(back[i]) > .6 || !(p.X >= 0 && p.X < first.Width && p.Y >= 0 &&
                p.Y < first.Height) || mask.At<byte>((int)p.Y,(int)p.X)==0) continue;
            int side = points[i].X < 160 ? 0 : 1;
            count[side]++;
            double shift = points[i].DistanceTo(p);
            if (shift < .4) still[side]++;
            if (shift > 1.2) motion[side]++;
        }
        bool Both(int[] votes) => count[0] >= 8 && count[1] >= 8 &&
            votes[0]*4 >= count[0]*3 && votes[1]*4 >= count[1]*3;
        return Both(still) ? "scene-still" : Both(motion) ? "scene-change" : "inconclusive";
    }
}
#endif
