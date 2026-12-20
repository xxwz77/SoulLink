using System.Buffers;
using System.Runtime.InteropServices;
using OpenCvSharp;
using OpenCvSharp.Dnn;

namespace SoulLink.CoopSeat;

// Each resource is leased independently. Serialize only the callers of the same
// native matcher/network (both have mutable state), never session I/O or input.
internal sealed class SharedResources(MapPack? mapPack = null, ReviewedMapCache? reviewedMaps = null)
{
    private readonly Slot<SeatMapFeatures> global = new(() => new SeatMapFeatures(AppContext.BaseDirectory, 256));
    private readonly Slot<SeatMapFeatures> mini = new(() => mapPack == null
        ? new SeatMapFeatures(AppContext.BaseDirectory, 2048) : new SeatMapFeatures(mapPack));
    private readonly Slot<Portraits> portraits = new(() => new Portraits());
    private readonly Slot<Routes> routes = new(() => new Routes());
    private readonly ReviewedMapCache reviewed = reviewedMaps ?? new();

    internal static string? GlobalIdentity()
    {
        try
        {
            string Digest(string name)
            {
                using var stream = File.OpenRead(Path.Combine(GameVision.Assets,"Map","Teyvat",name));
                return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
            }
            return Digest(ExecutionData.GlobalPoints) + Digest(ExecutionData.GlobalDescriptors);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal Lane Open() => new(this);
    internal (int Global, int Mini, int Portraits, int Routes) Loads =>
        (global.Loads, mini.Loads, portraits.Loads, routes.Loads);

    private sealed class Slot<T>(Func<T> load) where T : class, IDisposable
    {
        private readonly Lock gate = new();
        private T? item;
        private int users;
        internal int Loads { get; private set; }

        internal ComputeReply Use(Lane lane, Func<T, ComputeReply> run)
        {
            lock (gate)
            {
                if (item == null) { item = load(); Loads++; }
                if (lane.Leases.Add(Release)) users++;
                return run(item);
            }
        }

        private void Release()
        {
            lock (gate)
            {
                if (--users != 0) return;
                var last = item;
                item = null;
                last?.Dispose();
            }
        }
    }

    private sealed class Portraits : IDisposable
    {
        private readonly string[] names = File.ReadAllLines(Path.Combine(GameVision.Assets, "avatar_side_names.txt"));
        private readonly Net net = CvDnn.ReadNetFromOnnx(
            File.ReadAllBytes(Path.Combine(GameVision.Assets, "avatar_side_classify_sim.onnx")))
            ?? throw new InvalidDataException();
        internal string? Predict(Mat crop) => PotParty.ClassifyPortrait(net, names, crop);
        public void Dispose() => net.Dispose();
    }

    private sealed class Routes : IDisposable
    {
        private readonly Dictionary<(string Hash, string Avatar), SeatWaypoint[]> compiled = new();

        internal SeatWaypoint[] Resolve(string? hash, string? avatar)
        {
            if (hash is not { Length: 64 } || avatar == null || avatar != "" && !PotRoutes.ValidName(avatar))
                throw new InvalidDataException();
            if (compiled.TryGetValue((hash, avatar), out var route)) return route;
            // Never take a path or action text from the session. Read only the reviewed
            // resource matching this digest in this activation's verified package.
            var id = PotRoutes.Hashes.FirstOrDefault(pair => pair.Value == hash).Key;
            byte[] bytes = id != null
                ? GuestScriptResources.ReadChecked(PotRoutes.Resolve(Path.Combine(GameVision.Assets, "routes"), id), hash)
                : new GuestScriptAssets(AppContext.BaseDirectory).ReadReviewedRoute(hash);
            route = SeatRoute.Parse(bytes, avatar);
            if (compiled.Count >= 64) compiled.Remove(compiled.Keys.First());
            compiled.Add((hash, avatar), route);
            return route;
        }
        public void Dispose() => compiled.Clear();
    }

    internal sealed class Lane(SharedResources pool) : IDisposable
    {
        internal HashSet<Action> Leases { get; } = [];
        private readonly SeatMapFeatures.Window window = new();
        private readonly SeatMapFeatures.Window overview = new();
        private ReviewedMapCache.RouteLease? reviewedMap;
        private bool requestedReviewedMap;

        internal async Task<ComputeReply> ExecuteAsync(ComputeRequest request, Stream pipe, CancellationToken ct)
        {
            var prior = request.Prior;
            if (prior is { } at && (!double.IsFinite(at.X) || !double.IsFinite(at.Y) ||
                Math.Abs(at.X) > 32768 || Math.Abs(at.Y) > 32768)) throw new InvalidDataException();
            switch (request.Kind)
            {
                case "reviewed-map-open":
                    if (request.NodeCount is <= 0 or > ReviewedMapGeometry.MaxNodes ||
                        request.Prior != null || request.Hash != null || request.Avatar != null)
                        throw new InvalidDataException();
                    var routeBytes = new byte[request.NodeCount * ReviewedMapGeometry.RecordLength];
                    await pipe.ReadExactlyAsync(routeBytes.AsMemory(), ct);
                    if (requestedReviewedMap) return new();
                    requestedReviewedMap = true;
                    reviewedMap = pool.reviewed.Open(ReviewedMapGeometry.Decode(routeBytes), ct);
                    return new(Available: reviewedMap != null, Catalog: reviewedMap?.Catalog);
                case "reviewed-map-contains" when prior is { } point:
                    return reviewedMap?.Contains(point) is bool found ? new(Available: found) :
                        pool.mini.Use(this, m => new(m.ContainsFeatures(point)));
                case "route":
                    return pool.routes.Use(this, r => new(Route: r.Resolve(request.Hash, request.Avatar)));
                case "prepare" when request.Hash != null:
                    if (request.Hash.Length != 128 ||
                        GlobalIdentity() is not { } identity || identity != request.Hash) return new();
                    return pool.global.Use(this, _ => new(true, Name: identity, CanSearchOverview: true));
                case "prepare":
                    return pool.global.Use(this, _ => new(true, CanSearchOverview: true));
                case "overview" when request.Overview is { Valid: true } search && prior == null:
                    using (var canvas = await ReadAsync(pipe, 480, 270, MatType.CV_8UC1, ct))
                    using (var visible = await ReadAsync(pipe, 480, 270, MatType.CV_8UC1, ct))
                        return pool.global.Use(this, m => new(Match: m.LocateOverviewWindow(overview, canvas, visible, search)));
                case "contains" when prior != null:
                    return pool.mini.Use(this, m => new(m.ContainsFeatures(prior.Value)));
                case "portrait":
                    using (var crop = await ReadAsync(pipe, 82, 82, MatType.CV_8UC3, ct))
                        return pool.portraits.Use(this, m => new(Name: m.Predict(crop)));
            }
            var (w, h, slot) = request.Kind switch
            {
                "global" when prior == null => (480, 270, pool.global),
                "mini" when prior != null => (212, 212, pool.mini),
                "mini2" when prior != null => (424, 424, pool.mini),
                "reviewed-map-mini" when prior != null => (212, 212, pool.mini),
                "reviewed-map-mini2" when prior != null => (424, 424, pool.mini),
                _ => throw new InvalidDataException()
            };
            using var image = await ReadAsync(pipe, w, h, MatType.CV_8UC1, ct);
            using var mask = await ReadAsync(pipe, w, h, MatType.CV_8UC1, ct);
            if (prior is { } location && request.Kind is ("reviewed-map-mini" or "reviewed-map-mini2") &&
                reviewedMap?.TryLocate(image, mask, location, out var match) == true) return new(Match: match);
            return slot.Use(this, m => new(Match: prior is { } center
                ? m.LocateWindow(window, image, mask, center) : m.Locate(image, mask, null)));
        }

        private static async Task<Mat> ReadAsync(Stream pipe, int width, int height, MatType type, CancellationToken ct)
        {
            int length = width * height * (type == MatType.CV_8UC3 ? 3 : 1);
            var buffer = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                await pipe.ReadExactlyAsync(buffer.AsMemory(0, length), ct);
                var mat = new Mat(height, width, type);
                Marshal.Copy(buffer, 0, mat.Data, length);
                return mat;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        public void Dispose()
        {
            overview.Dispose();
            window.Dispose();
            reviewedMap?.Dispose();
            reviewedMap = null;
            foreach (var release in Leases) release();
            Leases.Clear();
        }
    }
}
