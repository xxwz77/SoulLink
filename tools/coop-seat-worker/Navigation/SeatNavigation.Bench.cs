#if SOLO_MAP_REPLAY
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    internal static ExecutionData BindImport(string directory)
    {
        var path = Directory.GetFiles(Path.Combine(directory, "import"), "index.json", SearchOption.AllDirectories).Single();
        var files = JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllBytes(path))!;
        return ExecutionData.Bind(new Job("",0,"","","",[],"",[],null){MapData = new(Path.GetDirectoryName(path)!,files)});
    }

    internal static unsafe int VerifyCells(string dir)
    {
        VerifyDistances();
        using var binding = BindImport(dir);
        var cells = ExecutionData.MapBytes(MappedCells.Name);
        var kp = ExecutionData.MapBytes("Teyvat_0_2048_SIFT.kp.bin");
        using var descriptors = Cv2.ImDecode(ExecutionData.MapBytes("Teyvat_0_2048_SIFT.mat.png"),ImreadModes.Grayscale);
        const int width = 470, height = 406, header = (width*height+1)*4;
        var starts = System.Runtime.InteropServices.MemoryMarshal.Cast<byte,int>(cells.AsSpan(0,header));
        var next = starts.ToArray();
        if (kp.Length != descriptors.Rows*28 || cells.Length != header+descriptors.Rows*136 ||
            starts[0] != 0 || starts[^1] != descriptors.Rows) throw new InvalidDataException();
        for (int i=0; i<descriptors.Rows; i++)
        {
            var point = new Point2f(BitConverter.ToSingle(kp,i*28), BitConverter.ToSingle(kp,i*28+4));
            var (x,y) = MapPack.CellAt(point);
            int cell = y*width+x;
            int row = next[cell]++;
            if (row >= starts[cell+1] ||
                !kp.AsSpan(i*28,8).SequenceEqual(cells.AsSpan(header+row*136,8)) ||
                !new ReadOnlySpan<byte>(descriptors.Ptr(i).ToPointer(),128).SequenceEqual(cells.AsSpan(header+row*136+8,128)))
                throw new InvalidDataException($"Mismatch at source row {i}");
        }
        for (int i=0;i<width*height;i++) if (next[i] != starts[i+1]) throw new InvalidDataException();
        Console.WriteLine($"Exact coordinates, descriptor bytes and order for {descriptors.Rows} rows.");
        return 0;
    }

    private static void VerifyDistances()
    {
        Cv2.SetNumThreads(2);
        using var random = new Mat(800,128,MatType.CV_8UC1);
        Cv2.Randu(random,Scalar.All(0),Scalar.All(256));
        using var full = new Mat();
        using var query = new Mat();
        using var reference = new BFMatcher(NormTypes.L2);
        using var subset = random.RowRange(0,280);
        using (var first = random.Row(0))
        using (var last = random.Row(799)) first.CopyTo(last);
        random.ConvertTo(full, MatType.CV_32F);
        foreach (double scale in new[] { 1d, .9, .75, .6, .4, 0 })
        {
            subset.ConvertTo(query, MatType.CV_8U, scale);
            query.ConvertTo(query, MatType.CV_32F);
            for (int mode=0; mode<2; mode++)
            {
                if (mode==1) query.Set(23,17,3.125f);
                var matches = SeatMapFeatures.LocalMatches(query,random);
                var baseline = reference.KnnMatch(query,full,2)
                    .Where(p=>p.Length==2 && p[0].Distance < .77*p[1].Distance).Select(p=>p[0]).ToArray();
                if (matches.Count != baseline.Length || matches.Where((m,i)=>m.QueryIdx!=baseline[i].QueryIdx ||
                    m.TrainIdx!=baseline[i].TrainIdx || m.Distance!=baseline[i].Distance).Any())
                    throw new InvalidDataException("Local L2, ratio or stable order differs from BFMatcher");
            }
        }
        Console.WriteLine("Exact BFMatcher parity for 3360 queries, ties and fractional fallback.");
    }

    internal static int BenchMap(string dir, string variant)
    {
        Cv2.SetNumThreads(2);

        string root = AppContext.BaseDirectory;
        using var process = Process.GetCurrentProcess();
        using var vision = new SeatVision(root);
        string[] files = Directory.GetFiles(Path.Combine(dir, "frames"), "*.jpg").Order().ToArray();
        var inputs = files.Select(path => {
            var m = Regex.Match(Path.GetFileName(path), @"_x(-?[\d.]+)_y(-?[\d.]+)_");
            return (path, prior: new WorldPoint(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)));
        }).ToArray();
        var clock = Stopwatch.StartNew();
        var cpu = process.TotalProcessorTime;
        void Record(string stage, object? data = null)
        {
            process.Refresh();
            Console.WriteLine(JsonSerializer.Serialize(new {stage, ms = clock.Elapsed.TotalMilliseconds,
                cpu = (process.TotalProcessorTime - cpu).TotalMilliseconds, ws = process.WorkingSet64/1048576d,
                peak = process.PeakWorkingSet64/1048576d, priv = process.PrivateMemorySize64/1048576d,
                allocated = GC.GetTotalAllocatedBytes()/1048576d, data}));
        }
        Record("base");
        using var binding = variant == "import" ? BindImport(dir) : null;
        var tileDir = Path.Combine(dir, "tiles");
        var pack = variant == "tiles" ? new MapPack(tileDir, File.ReadAllText(Path.Combine(tileDir,"pin")).Trim()) : null;
        SeatMapFeatures Open() => pack != null ? new(pack) : new(root,2048);
        using var mini = Open();
        var routePath = Path.Combine(dir,"task.json");
        int nodes = 0;
        if (File.Exists(routePath))
        {
            var route = BgiRouteAudit.Read(routePath, "万叶", true);
            SeatRoute.CheckFileMap(route, new SeatTeleportCatalog(root), mini, default);
            nodes = route.Length;
        }
        var covered = inputs.Select(f => mini.ContainsFeatures(f.prior)).ToArray();
        Record("preflight", new { nodes, covered = covered.Count(x => x), bytes = pack?.LoadedBytes });
        using (var global = SeatMapFeatures.PrepareGlobal(root))
        {
            Record("global");
            using var blank = new Mat(270,480,MatType.CV_8UC1);
            Cv2.Randu(blank, Scalar.All(0), Scalar.All(255));
            global.Locate(blank, null, null);
            Record("globalMatch");
        }
        Record("release");
        for (int round=0; round<4; round++)
        {
            var fits = new List<MapTransform?>();
            var timings = new List<double>();
            foreach (var (path,prior) in inputs)
            {
                using var frame = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
                long start = Stopwatch.GetTimestamp();
                var fit = vision.LocateMinimap(mini, frame, prior);
                timings.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                fits.Add(fit);
            }
            timings.Sort();
            Record("frames", new { round, total = fits.Count, found = fits.Count(f=> f!=null),
                hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fits))),
                mean = timings.Average(), median = timings[timings.Count/2], p95 = timings[(int)(timings.Count*.95)],
                reads = pack?.Reads });
        }
        return 0;
    }
}
#endif
