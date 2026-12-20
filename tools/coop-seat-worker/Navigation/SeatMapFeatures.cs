using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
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

internal sealed class PreflightMap : IDisposable
{
    internal IMapFeatures? Value;
    internal IMapFeatures? Take() => Interlocked.Exchange(ref Value, null);
    public void Dispose() => Take()?.Dispose();
}

// All search coordinates are hints. Only the fitted geometry of this frame
// may be returned to the input code. Scale refers to the 480 x 270 query.
internal readonly record struct OverviewSearch(int Slider, WorldPoint? Center, WorldPoint? Alternate, bool AllowGlobal)
{
    internal static bool InAtlas(WorldPoint at)
    {
        var p = SeatMapFeatures.ImagePoint(at, 256);
        return p.X is > 0 and < 5632 && p.Y is > 0 and < 4864;
    }

    internal bool Valid => Slider is >= 464 and <= 616 &&
        (Center is not { } a || InAtlas(a)) && (Alternate is not { } b || InAtlas(b));

    internal static bool Accept(MapTransform map, int slider) =>
        slider is >= 464 and <= 616 && Math.Abs(map.Rotation) <= 1.25 &&
        SeatMapDrag.ScaleMatches(map, slider) && InAtlas(SeatMapDrag.Position(map));
}

internal interface IMapFeatures : IDisposable
{
    bool ContainsFeatures(WorldPoint at);
    MapTransform? Locate(Mat gray, Mat? mask, WorldPoint? prior);
    MapTransform? LocateOverview(Mat gray, Mat mask, OverviewSearch search) =>
        search.AllowGlobal ? Locate(gray, mask, null) : null;
}

// The active route only sees indexed blocks covered by its signed plan. Fall
// back to the existing resource for excursions beyond it or a lost cache file.
internal sealed class RouteMapFeatures(MapPack pack, Func<IMapFeatures> openFallback) : IMapFeatures
{
    private SeatMapFeatures? tiled = new(pack);
    private IMapFeatures? fallback;

    public bool ContainsFeatures(WorldPoint at)
    {
        try
        {
            if (tiled is { } selected && pack.CanSearchAt(at)) return selected.ContainsFeatures(at);
        }
        catch (Exception error) when (MapPack.IsUnavailable(error)) { DropTiled(); }
        return (fallback ??= openFallback()).ContainsFeatures(at);
    }

    public MapTransform? Locate(Mat gray, Mat? mask, WorldPoint? prior)
    {
        try
        {
            if (prior is { } at && tiled is { } selected && pack.CanSearchAt(at)) return selected.Locate(gray, mask, at);
        }
        catch (Exception error) when (MapPack.IsUnavailable(error)) { DropTiled(); }
        return (fallback ??= openFallback()).Locate(gray, mask, prior);
    }

    private void DropTiled()
    {
        tiled?.Dispose();
        tiled = null;
    }

    public void Dispose()
    {
        DropTiled();
        fallback?.Dispose();
    }
}

internal sealed class SeatMapFeatures : IMapFeatures
{
    private const int FeatureRecordBytes = 28;
    private const int DescriptorBytes = 128;
    private const int Cell = MapPack.Cell;
    private readonly MapPack? _pack;
    private readonly MappedCells? _mapped;
    private readonly Point2f[] _points;
    private readonly Mat _bytes;
    private readonly SIFT _sift;
    private readonly Dictionary<(int X, int Y), List<int>> _cells = new();
    private readonly int _layer;
    private Mat? _floatDescriptors;
    internal sealed class Window : IDisposable
    {
        internal Mat? Descriptors;
        internal Point2f[] Points = [];
        internal (int X, int Y)? Center;
        public void Dispose()
        {
            Descriptors?.Dispose();
            Descriptors = null;
            Points = [];
            Center = null;
        }
    }
    private Window local = new();

    // Coordinator holds its native matcher lock during the call. Each lane
    // retains only its own small converted window across alternating calls.
    internal MapTransform? LocateWindow(Window window, Mat gray, Mat mask, WorldPoint at)
    {
        var own = local;
        local = window;
        try { return Locate(gray, mask, at); }
        finally { local = own; }
    }
    private FlannBasedMatcher? _global;

    internal SeatMapFeatures(MapPack pack)
    {
        _pack = pack;
        _layer = 2048;
        _points = [];
        _bytes = new Mat();
        _sift = SIFT.Create(280, contrastThreshold: 0.013);
    }

    public SeatMapFeatures(string bgiRoot, int layer)
    {
        _layer = layer;
        var packaged = Path.Combine(AppContext.BaseDirectory, "Assets", "Map", "Teyvat");
        var directory = Directory.Exists(packaged) ? packaged : Path.Combine(bgiRoot, "Assets", "Map", "Teyvat");
        string map = Path.Combine(directory, $"Teyvat_0_{layer}_SIFT");
        if (layer == 2048 && ExecutionData.HasCells)
        {
            _mapped = new MappedCells();
            _points = [];
            _bytes = new Mat();
            _sift = SIFT.Create(280, contrastThreshold: 0.013);
            return;
        }
        using var records = ExecutionData.OpenMap(map + ".kp.bin");
        if (records.Length < FeatureRecordBytes || records.Length % FeatureRecordBytes != 0)
            throw new InvalidDataException("地图特征点记录损坏。");

        _points = new Point2f[records.Length / FeatureRecordBytes];
        var width = 22 * layer;
        var height = 19 * layer;
        Span<byte> row = stackalloc byte[FeatureRecordBytes];
        for (var i = 0; i < _points.Length; i++)
        {
            records.ReadExactly(row);
            var point = new Point2f(BinaryPrimitives.ReadSingleLittleEndian(row), BinaryPrimitives.ReadSingleLittleEndian(row[4..]));
            if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || point.X < 0 || point.Y < 0 || point.X >= width || point.Y >= height)
                throw new InvalidDataException("地图特征点坐标损坏。");
            _points[i] = point;
            var key = CellAt(point);
            if (!_cells.TryGetValue(key, out var list))
                _cells.Add(key, list = []);
            list.Add(i);
        }
        _bytes = ReadDescriptors(map + ".mat.png");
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

    private static unsafe Mat ReadDescriptors(string path)
    {
        using var input = ExecutionData.OpenMap(path);
        using var mapping = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(input, null, 0,
            System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read, HandleInheritability.None, true);
        using var view = mapping.CreateViewAccessor(0, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read);
        byte* ptr = null;
        var handle = view.SafeMemoryMappedViewHandle;
        handle.AcquirePointer(ref ptr);
        try
        {
            using var image = Mat.FromPixelData(1, checked((int)input.Length), MatType.CV_8UC1, (IntPtr)ptr);
            return Cv2.ImDecode(image, ImreadModes.Grayscale);
        }
        finally { handle.ReleasePointer(); }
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
        // A coverage check must not evict the active session's matcher or
        // materialize floating-point descriptors for every point in a file.
        if (_pack != null) return _pack.ContainsFeatures(at);
        int count = 0;
        var cell = CellAt(ImagePoint(at, _layer));
        if (_mapped != null) return _mapped.Window(cell) >= 30;
        foreach (var indices in Neighborhood(cell))
            if ((count += indices.Count) >= 30) return true;
        return false;
    }

    public MapTransform? Locate(Mat gray, Mat? mask, WorldPoint? prior) =>
        LocateCore(gray, mask, prior, null);

    public MapTransform? LocateOverview(Mat gray, Mat mask, OverviewSearch search) =>
        _layer == 256 && search.Valid ? LocateCore(gray, mask, null, search) : null;

    internal MapTransform? LocateOverviewWindow(Window window, Mat gray, Mat mask, OverviewSearch search)
    {
        var own = local;
        local = window;
        try { return LocateOverview(gray, mask, search); }
        finally { local = own; }
    }

    private MapTransform? LocateCore(Mat gray, Mat? mask, WorldPoint? prior, OverviewSearch? search)
    {
        using var descriptors = new Mat();
        using var inputMask = mask is null ? null : InputArray.Create(mask);
        _sift.DetectAndCompute(gray, inputMask, out KeyPoint[] keypoints, descriptors);
        if (descriptors.Empty() || keypoints.Length < 8)
            return null;

        // Extract once even when a stale prior misses and a global retry is allowed.
        MapTransform? Local(WorldPoint expected)
        {
            EnsureLocal(ImagePoint(expected, _layer));
            IEnumerable<DMatch> candidates;
            if (local.Descriptors is null || local.Points.Length < 8)
                return null;
            if (local.Descriptors.Type() == MatType.CV_32FC1)
            {
                using var bf = new BFMatcher(NormTypes.L2);
                candidates = bf.KnnMatch(descriptors, local.Descriptors, 2)
                    .Where(pair => pair.Length == 2 && pair[0].Distance < .77 * pair[1].Distance).Select(pair => pair[0]);
            }
            else candidates = LocalMatches(descriptors, local.Descriptors);
            return Fit(gray, keypoints, candidates, local.Points, expected, search);
        }

        if (_layer == 2048)
            return Local(prior ?? throw new InvalidOperationException("局部小地图匹配需要可验证的参考位置。"));
        if (search is { } query)
        {
            if (query.Center is { } center && Local(center) is { } primary) return primary;
            if (query.Alternate is { } alternate && Local(alternate) is { } secondary) return secondary;
            if (!query.AllowGlobal) return null;
        }
        EnsureGlobal();
        var global = _global!.KnnMatch(descriptors, 2)
            .Where(pair => pair.Length == 2 && pair[0].Distance < .77 * pair[1].Distance)
            .Select(pair => pair[0]);
        return Fit(gray, keypoints, global, _points, prior, search);
    }

    private MapTransform? Fit(Mat gray, KeyPoint[] keypoints, IEnumerable<DMatch> candidates,
        Point2f[] trainPoints, WorldPoint? prior, OverviewSearch? search)
    {
        var matches = candidates.OrderBy(match => match.Distance).DistinctBy(match => match.TrainIdx).ToArray();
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
        if (search is { } query &&
            !OverviewSearch.Accept(transform with { A = transform.A / 4, B = transform.B / 4 }, query.Slider))
            return null;
        // The 7 x 7 overview window is at least 288 atlas pixels from its
        // search seed to each edge. Leave room for independent inliers.
        if (prior is { } anchor && !(WorldPosition(transform.ToMap(gray.Width / 2.0, gray.Height / 2.0), _layer)
            .DistanceTo(anchor) <= (search.HasValue ? 880 : 90))) return null;
        return transform;
    }

    internal static unsafe List<DMatch> LocalMatches(Mat descriptors, Mat train)
    {
        var accepted = new List<DMatch>(descriptors.Rows);
        using var query = new Mat();
        using var exact = new Mat();
        if (Avx2.IsSupported && train.IsContinuous() && train.Cols == DescriptorBytes && descriptors.Cols == DescriptorBytes)
        {
            descriptors.ConvertTo(query, MatType.CV_8U);
            query.ConvertTo(exact, MatType.CV_32F);
            // SIFT normally returns byte-valued floats. Only use integer
            // distance if conversion is lossless for this particular frame.
            if (Cv2.Norm(descriptors, exact, NormTypes.L1) == 0 && query.IsContinuous())
            {
                int count = query.Rows, rows = train.Rows;
                nint source = query.Data, reference = train.Data;
                if ((long)count * rows >= 60000 && Cv2.GetNumThreads() >= 2)
                {
                    int split = count / 2;
                    var tail = new List<DMatch>(count-split);
                    Parallel.Invoke(
                        () => MatchBytes((byte*)source, 0, split, (byte*)reference, rows, accepted),
                        () => MatchBytes((byte*)source, split, count, (byte*)reference, rows, tail));
                    accepted.AddRange(tail);
                }
                else MatchBytes((byte*)source, 0, count, (byte*)reference, rows, accepted);
                GC.KeepAlive(train);
                GC.KeepAlive(query);
                return accepted;
            }
        }
        using var full = new Mat();
        train.ConvertTo(full, MatType.CV_32F);
        using var matcher = new BFMatcher(NormTypes.L2);
        foreach (var pair in matcher.KnnMatch(descriptors, full, 2))
            if (pair.Length == 2 && pair[0].Distance < .77 * pair[1].Distance) accepted.Add(pair[0]);
        return accepted;
    }

    // 128 * 255^2 < 2^24. Squared distances are exact both here and in
    // float L2. Preserve original ties and compare the same two float roots.
    private static unsafe void MatchBytes(byte* query, int start, int count, byte* train, int rows, List<DMatch> accepted)
    {
        static Vector256<int> Square(Vector256<short> a, byte* b)
        {
            var delta = Avx2.Subtract(a, Avx2.ConvertToVector256Int16(b));
            return Avx2.MultiplyAddAdjacent(delta, delta);
        }
        query += start*DescriptorBytes;
        for (int i=start; i<count; i++, query+=DescriptorBytes)
        {
            var a = Avx2.ConvertToVector256Int16(query);
            var b = Avx2.ConvertToVector256Int16(query+16);
            var c = Avx2.ConvertToVector256Int16(query+32);
            var d = Avx2.ConvertToVector256Int16(query+48);
            var e = Avx2.ConvertToVector256Int16(query+64);
            var f = Avx2.ConvertToVector256Int16(query+80);
            var g = Avx2.ConvertToVector256Int16(query+96);
            var h = Avx2.ConvertToVector256Int16(query+112);
            int best = int.MaxValue, second = int.MaxValue, index = -1;
            byte* p = train;
            for (int k=0; k<rows; k++, p+=DescriptorBytes)
            {
                var lo = Square(a,p)+Square(b,p+16)+Square(c,p+32)+Square(d,p+48);
                var hi = Square(e,p+64)+Square(f,p+80)+Square(g,p+96)+Square(h,p+112);
                int dist = Vector256.Sum(lo+hi);
                if (dist >= second) continue;
                if (dist < best) { second = best; best = dist; index = k; }
                else second = dist;
            }
            float distance = MathF.Sqrt(best);
            if (distance < .77 * MathF.Sqrt(second)) accepted.Add(new DMatch(i,index,distance));
        }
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
        // Keep the byte atlas for subsequent local windows after a full search.
    }

    internal int? CountViewport(WorldPoint center, int slider)
    {
        if (_layer != 256 || slider is < 464 or > 616 || !OverviewSearch.InAtlas(center)) return null;
        var p = ImagePoint(center, 256);
        var unit = .25 / SeatMapDrag.PixelsPerUnit(slider);
        double left = p.X - 960 * unit, right = p.X + 960 * unit;
        double top = p.Y - 540 * unit, bottom = p.Y + 540 * unit;
        int count = 0;
        for (int y = Math.Max(0, (int)top / Cell); y <= (int)bottom / Cell; y++)
        for (int x = Math.Max(0, (int)left / Cell); x <= (int)right / Cell; x++)
        {
            if (!_cells.TryGetValue((x, y), out var bucket)) continue;
            if (x * Cell >= left && (x + 1) * Cell <= right && y * Cell >= top && (y + 1) * Cell <= bottom)
                count += bucket.Count;
            else foreach (var i in bucket)
            {
                var at = _points[i];
                if (at.X >= left && at.X <= right && at.Y >= top && at.Y <= bottom) count++;
            }
        }
        return count;
    }

    private IEnumerable<List<int>> Neighborhood((int X, int Y) cell)
    {
        for (int y = cell.Y - 3; y <= cell.Y + 3; y++)
            for (int x = cell.X - 3; x <= cell.X + 3; x++)
                if (_cells.TryGetValue((x, y), out var indices))
                    yield return indices;
    }

    private unsafe void EnsureLocal(Point2f center)
    {
        var cell = CellAt(center);
        if (local.Center == cell)
            return;
        var groups = _pack?.Nearby(cell).ToArray();
        var indices = groups == null && _mapped == null ? Neighborhood(cell).ToArray() : null;
        int count = _mapped?.Window(cell) ?? groups?.Sum(g => g.Count) ?? indices!.Sum(g => g.Count);
        var points = new Point2f[count];
        Mat? next = null;
        if (count > 0)
        {
            using var bytes = new Mat(count, DescriptorBytes, MatType.CV_8UC1);
            int dest = 0;
            if (_mapped != null) _mapped.Window(cell, points, bytes);
            else if (groups != null)
            {
                foreach (var group in groups)
                    foreach (var row in group)
                    {
                        points[dest] = row.Point;
                        Marshal.Copy(row.Bytes, row.Offset, bytes.Ptr(dest++), DescriptorBytes);
                    }
            }
            else
            {
                foreach (var group in indices!)
                    foreach (int index in group)
                    {
                        points[dest] = _points[index];
                        Buffer.MemoryCopy(_bytes.Ptr(index).ToPointer(), bytes.Ptr(dest++).ToPointer(),
                            DescriptorBytes, DescriptorBytes);
                    }
                GC.KeepAlive(_bytes);
            }
            if (Avx2.IsSupported) next = new Mat(bytes, new Rect(0, 0, DescriptorBytes, count));
            else
            {
                next = new Mat();
                try { bytes.ConvertTo(next, MatType.CV_32FC1); }
                catch { next.Dispose(); throw; }
            }
        }
        local.Descriptors?.Dispose();
        local.Descriptors = next;
        local.Points = points;
        local.Center = cell;
    }

    private static (int X, int Y) CellAt(Point2f p) => ((int)p.X / Cell, (int)p.Y / Cell);

    internal void ClearLocalWindow() => local.Dispose();

    public void Dispose()
    {
        _mapped?.Dispose();
        _global?.Dispose();
        _floatDescriptors?.Dispose();
        ClearLocalWindow();
        _sift.Dispose();
        _bytes.Dispose();
    }
}
