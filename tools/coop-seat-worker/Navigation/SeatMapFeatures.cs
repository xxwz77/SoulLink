using System.Buffers.Binary;
using System.Runtime.InteropServices;
using OpenCvSharp;
using OpenCvSharp.Features2D;

namespace SoulLink.CoopSeat;

internal readonly record struct MapTransform(double A, double B, double X, double Y)
{
    public double Scale => double.Hypot(A, B);
    public double Rotation => Math.Atan2(B, A) * 180 / Math.PI;

    public Point2f ToMap(double x, double y) => new((float)(A * x - B * y + X), (float)(B * x + A * y + Y));

    public Point ToScreen(Point2f map)
    {
        var x = map.X - X;
        var y = map.Y - Y;
        var square = A * A + B * B;
        return new Point((int)Math.Round((A * x + B * y) / square), (int)Math.Round((-B * x + A * y) / square));
    }
}

internal sealed class SeatMapFeatures : IDisposable
{
    private const int FeatureRecordBytes = 28;
    private const int DescriptorBytes = 128;
    private const int Cell = 96;
    private readonly Point2f[] _points;
    private readonly Mat _bytes;
    private readonly SIFT _sift;
    private readonly Dictionary<(int X, int Y), List<int>> _cells = new();
    private readonly int _layer;
    private Mat? _floatDescriptors;
    private Mat? _localFloat;
    private Point2f[] _localPoints = [];
    private (int X, int Y)? _localCenter;
    private FlannBasedMatcher? _global;

    public SeatMapFeatures(string bgiRoot, int layer)
    {
        _layer = layer;
        var packaged = Path.Combine(AppContext.BaseDirectory, "Assets", "Map", "Teyvat");
        var directory = Directory.Exists(packaged) ? packaged : Path.Combine(bgiRoot, "Assets", "Map", "Teyvat");
        string map = Path.Combine(directory, $"Teyvat_0_{layer}_SIFT");
        var records = File.ReadAllBytes(map + ".kp.bin");
        if (records.Length < FeatureRecordBytes || records.Length % FeatureRecordBytes != 0)
            throw new InvalidDataException("地图特征点记录损坏。");

        _points = new Point2f[records.Length / FeatureRecordBytes];
        var width = 22 * layer;
        var height = 19 * layer;
        for (var i = 0; i < _points.Length; i++)
        {
            var row = records.AsSpan(i * FeatureRecordBytes, FeatureRecordBytes);
            var point = new Point2f(BinaryPrimitives.ReadSingleLittleEndian(row), BinaryPrimitives.ReadSingleLittleEndian(row[4..]));
            if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || point.X < 0 || point.Y < 0 || point.X >= width || point.Y >= height)
                throw new InvalidDataException("地图特征点坐标损坏。");
            _points[i] = point;
            if (layer == 2048)
            {
                var key = CellAt(point);
                if (!_cells.TryGetValue(key, out var list))
                    _cells.Add(key, list = []);
                list.Add(i);
            }
        }
        _bytes = Cv2.ImDecode(File.ReadAllBytes(map + ".mat.png"), ImreadModes.Grayscale);
        try
        {
            if (_bytes.Empty() || _bytes.Cols != DescriptorBytes || _bytes.Rows != _points.Length)
                throw new InvalidDataException("地图描述子与特征点记录数量不匹配。");
            _sift = SIFT.Create(layer == 2048 ? 280 : 650, contrastThreshold: layer == 2048 ? 0.013 : 0.025);
        }
        catch
        {
            _bytes.Dispose();
            throw;
        }
    }

    public static Point2f ImagePoint(WorldPoint point, int layer)
    {
        double scale = layer / 1024.0;
        return new Point2f((float)((16384 - point.X) * scale), (float)((12288 - point.Y) * scale));
    }

    public static WorldPoint WorldPosition(Point2f image, int layer)
    {
        double scale = layer / 1024.0;
        return new WorldPoint(16384 - image.X / scale, 12288 - image.Y / scale);
    }

    public bool ContainsFeatures(WorldPoint at)
    {
        EnsureLocal(ImagePoint(at, _layer));
        return _localPoints.Length >= 30;
    }

    public MapTransform? Locate(Mat gray, Mat? mask, WorldPoint? prior)
    {
        using var descriptors = new Mat();
        using var inputMask = mask is null ? null : InputArray.Create(mask);
        _sift.DetectAndCompute(gray, inputMask, out KeyPoint[] keypoints, descriptors);
        if (descriptors.Empty() || keypoints.Length < 8)
            return null;

        Point2f[] trainPoints;
        DMatch[][] neighbors;
        if (_layer == 2048)
        {
            if (prior is not { } expected)
                throw new InvalidOperationException("局部小地图匹配需要可验证的参考位置。");
            EnsureLocal(ImagePoint(expected, _layer));
            if (_localFloat is null || _localPoints.Length < 8)
                return null;
            using var bruteForce = new BFMatcher(NormTypes.L2);
            neighbors = bruteForce.KnnMatch(descriptors, _localFloat, 2);
            trainPoints = _localPoints;
        }
        else
        {
            EnsureGlobal();
            neighbors = _global!.KnnMatch(descriptors, 2);
            trainPoints = _points;
        }

        var matches = neighbors.Where(pair => pair.Length == 2 && pair[0].Distance < 0.77 * pair[1].Distance)
            .Select(pair => pair[0]).OrderBy(match => match.Distance).DistinctBy(match => match.TrainIdx).ToArray();
        if (matches.Length < 8)
            return null;

        var queryPoints = matches.Select(m => keypoints[m.QueryIdx].Pt).ToArray();
        var mapPoints = matches.Select(m => trainPoints[m.TrainIdx]).ToArray();
        using var from = Mat.FromArray(queryPoints);
        using var to = Mat.FromArray(mapPoints);
        using var inliers = new Mat();
        using var affine = Cv2.EstimateAffinePartial2D(from, to, inliers, RobustEstimationAlgorithms.RANSAC, 3.0, 1500, 0.995, 10);
        if (affine is null || affine.Empty())
            return null;

        var accepted = queryPoints.Where((_, i) => inliers.At<byte>(i) != 0).ToArray();
        if (accepted.Length < Math.Max(8, matches.Length / 3) ||
            accepted.Max(p => p.X) - accepted.Min(p => p.X) < 28 ||
            accepted.Max(p => p.Y) - accepted.Min(p => p.Y) < 28)
            return null;

        var transform = new MapTransform(affine.At<double>(0, 0), affine.At<double>(1, 0), affine.At<double>(0, 2), affine.At<double>(1, 2));
        if (!double.IsFinite(transform.Scale) || transform.Scale is < 0.20 or > 6 ||
            (_layer == 256 && Math.Abs(transform.Rotation) > 2.5))
            return null;
        if (prior is { } anchor && WorldPosition(transform.ToMap(gray.Width / 2.0, gray.Height / 2.0), _layer).DistanceTo(anchor) > 90)
            return null;
        return transform;
    }

    internal static SeatMapFeatures PrepareGlobal(string root)
    {
        var features = new SeatMapFeatures(root, 256);
        try { features.EnsureGlobal(); return features; }
        catch { features.Dispose(); throw; }
    }

    private void EnsureGlobal()
    {
        if (_global is not null)
            return;
        _floatDescriptors = new Mat();
        _bytes.ConvertTo(_floatDescriptors, MatType.CV_32FC1);
        _global = new FlannBasedMatcher();
        _global.Add([_floatDescriptors]);
        _global.Train();
    }

    private void EnsureLocal(Point2f center)
    {
        var cell = CellAt(center);
        if (_localCenter == cell)
            return;
        var rows = new List<int>();
        for (int y = cell.Y - 3; y <= cell.Y + 3; y++)
            for (int x = cell.X - 3; x <= cell.X + 3; x++)
                if (_cells.TryGetValue((x, y), out var indices))
                    rows.AddRange(indices);

        _localFloat?.Dispose();
        _localFloat = null;
        _localPoints = rows.Select(i => _points[i]).ToArray();
        _localCenter = cell;
        if (rows.Count == 0)
            return;
        using var bytes = new Mat(rows.Count, DescriptorBytes, MatType.CV_8UC1);
        var buffer = new byte[DescriptorBytes];
        for (var i = 0; i < rows.Count; i++)
        {
            Marshal.Copy(_bytes.Ptr(rows[i]), buffer, 0, DescriptorBytes);
            Marshal.Copy(buffer, 0, bytes.Ptr(i), DescriptorBytes);
        }
        _localFloat = new Mat();
        bytes.ConvertTo(_localFloat, MatType.CV_32FC1);
    }

    private static (int X, int Y) CellAt(Point2f p) => ((int)p.X / Cell, (int)p.Y / Cell);

    public void Dispose()
    {
        _global?.Dispose();
        _floatDescriptors?.Dispose();
        _localFloat?.Dispose();
        _sift.Dispose();
        _bytes.Dispose();
    }
}
