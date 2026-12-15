using OpenCvSharp;

namespace SoulLink.CoopSeat;

// One bounded tile cache and one native matcher per approved index in this
// coordinator. Every lane keeps its own immutable search scope and lease.
internal sealed class ReviewedMapCache(Func<(string Folder, MapPackApproval Approval)?> readCurrent)
{
    private readonly Lock registry = new();
    private readonly Dictionary<string, Generation> generations = new(StringComparer.Ordinal);
    private int loads, matchers;

    internal ReviewedMapCache() : this(ReadRuntimeApproval) { }

    private static (string, MapPackApproval)? ReadRuntimeApproval()
    {
        string? path = MapPack.RuntimeDirectory;
        return path == null || !Directory.Exists(path) ? null : (path, MapPackApproval.Read(path));
    }

    internal (int Active, int Loads, int Matchers, int Reads) Observed
    {
        get
        {
            lock (registry) return (generations.Count, loads, matchers,
                generations.Values.Sum(entry => entry.Pack.IsValueCreated ? entry.Pack.Value.Reads : 0));
        }
    }

    internal RouteLease? Open(SeatWaypoint[] nodes, CancellationToken request)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(request);
        limit.CancelAfter(TimeSpan.FromSeconds(6));
        var ct = limit.Token;
        Generation? retained = null;
        bool leased = false;
        try
        {
            if (readCurrent() is not { } source) return null;
            string digest = source.Approval.IndexDigest;
            lock (registry)
            {
                if (!generations.TryGetValue(digest, out retained))
                {
                    retained = new Generation(source.Folder, digest, () => Interlocked.Increment(ref matchers));
                    generations.Add(digest, retained);
                    loads++;
                }
                retained.Users++;
            }
            // Geometry and coverage checks do not hold the registry or native
            // matcher lock. File decoding takes the tile-cache lock one block at a time.
            var pack = retained.Pack.Value;
            var scope = pack.PlanRoute(nodes, ct);
            pack.VerifyRoute(nodes, scope, ct);
            var lease = new RouteLease(this, retained, scope);
            leased = true;
            return lease;
        }
        catch (OperationCanceledException) when (!request.IsCancellationRequested) { return null; }
        catch (Exception error) when (MapPack.IsUnavailable(error)) { return null; }
        finally
        {
            if (!leased && retained != null) Release(retained);
        }
    }

    private void Release(Generation generation)
    {
        lock (registry)
        {
            if (--generation.Users != 0) return;
            generations.Remove(generation.Digest);
        }
        generation.Dispose();
    }

    internal sealed class Generation(string folder, string digest, Action matcherOpened) : IDisposable
    {
        internal string Digest => digest;
        internal int Users;
        internal Lazy<MapPack> Pack { get; } = new(() => new MapPack(folder, digest));
        private readonly Lock matcherGate = new();
        private SeatMapFeatures? matcher;
        private object? lastLane;

        internal MapTransform? Locate(object lane, Mat gray, Mat mask, WorldPoint at)
        {
            lock (matcherGate)
            {
                if (matcher == null)
                {
                    matcher = new SeatMapFeatures(Pack.Value);
                    matcherOpened();
                }
                if (!ReferenceEquals(lane, lastLane)) matcher.ClearLocalWindow();
                lastLane = lane;
                return matcher.Locate(gray, mask, at);
            }
        }

        internal void EndLane(object lane)
        {
            lock (matcherGate)
            {
                if (!ReferenceEquals(lane, lastLane)) return;
                matcher?.ClearLocalWindow();
                lastLane = null;
            }
        }

        public void Dispose() => matcher?.Dispose();
    }

    internal sealed class RouteLease(ReviewedMapCache owner, Generation source, IReadOnlySet<(int,int)> scope) : IDisposable
    {
        // The scratch window may be reused on this lane, and is cleared on a
        // switch or when the owning session disconnects.
        private readonly object lane = new();
        private bool unavailable;
        internal MapPack.Block Catalog => source.Pack.Value.Manifest.Teleports;

        internal bool? Contains(WorldPoint at)
        {
            if (unavailable || !MapPack.CanSearchAt(at, scope)) return null;
            try { return source.Pack.Value.ContainsFeatures(at); }
            catch (Exception error) when (MapPack.IsUnavailable(error)) { unavailable = true; return null; }
        }

        internal bool TryLocate(Mat gray, Mat mask, WorldPoint at, out MapTransform? match)
        {
            match = null;
            if (unavailable || !MapPack.CanSearchAt(at, scope)) return false;
            try { match = source.Locate(lane, gray, mask, at); return true; }
            catch (Exception error) when (MapPack.IsUnavailable(error)) { unavailable = true; return false; }
        }

        public void Dispose()
        {
            source.EndLane(lane);
            owner.Release(source);
        }
    }
}
