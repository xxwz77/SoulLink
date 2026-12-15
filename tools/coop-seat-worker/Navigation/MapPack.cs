using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

// A read-only snapshot. Live callers must get the index digest from a reviewed
// release, never from the data directory. The CLI uses an explicit offline pin.
// No path, native library or action is accepted from the map index.
internal sealed class MapPack
{
    internal const int Cell = 96, Side = 16, Stride = 136;
    internal const string Format = "soullink-teyvat-sift-2048-v1";
    internal sealed record Block(string Hash, int Length);
    internal sealed record Tile(int X, int Y, Block Data);
    internal sealed record Index(string Format, Block Teleports, Tile[] Tiles);
    internal readonly record struct Row(Point2f Point, byte[] Bytes, int Offset);
    private sealed record Loaded(Dictionary<(int,int), List<Row>> Cells, int Size, long Stamp);
    private readonly Dictionary<(int,int), Tile> tiles = [];
    private readonly Dictionary<(int,int), Loaded> cache = [];
    private readonly Lock cacheGate = new();
    private readonly string root;
    private readonly IReadOnlySet<(int,int)>? routeScope;
    private readonly Index? manifest;
    private readonly SharedCompute? remote;
    private long stamp;
    internal int LoadedBytes { get; private set; }
    internal int Reads { get; private set; }
    internal const int CacheLimit = 8 * 1024 * 1024;
    internal Index Manifest => manifest ?? throw new InvalidOperationException("共享地图索引由协调进程持有。");
    internal SeatTeleportCatalog Teleports { get; }
    internal static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static string FileName(string hash)
    {
        if (hash is not { Length: 64 } || hash.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("地图摘要无效。");
        return hash + ".slmap";
    }

    internal static byte[] Read(string folder, string hash, int max, int? length = null)
    {
        string file = Path.Combine(folder, FileName(hash));
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length <= 0 || input.Length > max || length.HasValue && input.Length != length)
            throw new InvalidDataException("地图资源长度不符。");
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1 || Digest(bytes) != hash) throw new InvalidDataException("地图资源摘要不符。");
        return bytes;
    }

    internal static Index ReadIndex(string folder, string digest)
    {
        var index = JsonSerializer.Deserialize<Index>(Read(folder, digest, 512 * 1024), new JsonSerializerOptions
        {
            AllowDuplicateProperties = false, RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        });
        if (index is not { Format: Format, Teleports.Length: > 0 and <= 4194304, Tiles.Length: > 0 and <= 780 })
            throw new InvalidDataException("地图目录无效。");
        _ = FileName(index.Teleports.Hash);
        var occupied = new HashSet<(int,int)>();
        long total = 0;
        foreach (var tile in index.Tiles)
        {
            if (tile == null || tile.X is < 0 or >= 30 || tile.Y is < 0 or >= 26 ||
                !occupied.Add((tile.X,tile.Y)) || tile.Data.Length is <= 0 or > CacheLimit / 2 ||
                tile.Data.Length % Stride != 0 || (total += tile.Data.Length) > 256L * 1024 * 1024)
                throw new InvalidDataException("地图分块无效。");
            _ = FileName(tile.Data.Hash);
        }
        return index;
    }

    internal MapPack(string directory, string digest) : this(directory, ReadIndex(directory, digest)) { }

    // Staging validates the destination against the already pinned source
    // manifest before making the new index visible to other readers.
    internal MapPack(string directory, Index verified) : this(directory, verified, null, null) { }

    private MapPack(string directory, Index verified, IReadOnlySet<(int,int)>? scope, SeatTeleportCatalog? catalog)
    {
        root = Path.GetFullPath(directory);
        manifest = verified;
        routeScope = scope;
        foreach (var tile in Manifest.Tiles)
            if (scope == null || scope.Contains((tile.X, tile.Y))) tiles.Add((tile.X,tile.Y), tile);
        var tp = Manifest.Teleports;
        Teleports = catalog ?? new SeatTeleportCatalog(Read(root, tp.Hash, 4194304, tp.Length));
    }

    private MapPack(string directory, SharedCompute shared, Block catalog)
    {
        root = directory;
        remote = shared;
        Teleports = new SeatTeleportCatalog(Read(directory, catalog.Hash, 4194304, catalog.Length));
    }

    internal static string? RuntimeDirectory => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) is { Length: > 0 } root
        ? Path.Combine(root, "SoulLink", "ExecutorMaps", "Teyvat") : null;

    internal static MapPack? TryForRoute(SeatWaypoint[] nodes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? directory = RuntimeDirectory;
        if (directory == null || !Directory.Exists(directory)) return null;
        if (SharedCompute.Current is { } shared)
        {
            if (nodes.Length is <= 0 or > ReviewedMapGeometry.MaxNodes) return null;
            Block? catalog;
            try { catalog = shared.OpenReviewedMap(nodes, ct); }
            catch (Exception error) when (!ct.IsCancellationRequested &&
                (IsUnavailable(error) || error is OperationCanceledException))
            {
                // The optional request can lose the channel. Subsequent operations
                // use the worker's original signed resources for this task.
                if (ReferenceEquals(SharedCompute.Current, shared)) SharedCompute.Current = null;
                return null;
            }
            if (catalog != null)
            {
                try { return new MapPack(directory, shared, catalog); }
                catch (Exception error) when (IsUnavailable(error)) { }
            }
            return null;
        }
        try
        {
            return OpenApprovedRoute(directory, MapPackApproval.Read(directory), nodes, ct);
        }
        catch (Exception error) when (IsUnavailable(error)) { return null; }
    }

    internal static MapPack OpenApprovedRoute(string directory, MapPackApproval approval, SeatWaypoint[] nodes, CancellationToken ct)
    {
        var all = new MapPack(directory, approval.IndexDigest);
        var scope = all.PlanRoute(nodes, ct);
        var pack = new MapPack(directory, all.Manifest, scope, all.Teleports);
        pack.VerifyRoute(nodes, scope, ct);
        return pack;
    }

    internal IReadOnlySet<(int,int)> PlanRoute(SeatWaypoint[] nodes, CancellationToken ct)
    {
        foreach (var node in nodes)
        {
            ct.ThrowIfCancellationRequested();
            if (node.Type == "teleport" && Teleports.Resolve(node.Point, node.Action == "force_tp").Layer != null)
                throw new NotSupportedException("通用地图包仅支持地表路线。");
        }
        return BgiRouteAudit.Plan(nodes, Teleports, ct);
    }

    internal void VerifyRoute(SeatWaypoint[] nodes, IReadOnlySet<(int,int)> scope, CancellationToken ct)
    {
        foreach (var cell in scope)
        {
            ct.ThrowIfCancellationRequested();
            if (tiles.TryGetValue(cell, out var tile)) Load(tile);
        }
        BgiRouteAudit.RequireCoverage(nodes, this, ct);
    }

    internal IMapFeatures OpenRouteMatcher(string fallbackRoot) => remote?.ReviewedMap(fallbackRoot) ?? new RouteMapFeatures(this,
        () => ExecutionData.SharedMap(2048) ?? new SeatMapFeatures(fallbackRoot, 2048));

    internal static bool IsUnavailable(Exception error) => error is IOException or InvalidDataException or
        UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException or
        FormatException or KeyNotFoundException or InvalidOperationException;

    internal bool CanSearchAt(WorldPoint at) => routeScope == null || CanSearchAt(at, routeScope);

    internal static bool CanSearchAt(WorldPoint at, IReadOnlySet<(int,int)> scope)
    {
        var position = SeatMapFeatures.ImagePoint(at, 2048);
        if (position.X is < 0 or >= 22 * 2048 || position.Y is < 0 or >= 19 * 2048) return false;
        var cell = CellAt(position);
        for (int y = Math.Max(0, cell.Y - 3) / Side; y <= (cell.Y + 3) / Side; y++)
            for (int x = Math.Max(0, cell.X - 3) / Side; x <= (cell.X + 3) / Side; x++)
                if (!scope.Contains((x, y))) return false;
        return true;
    }

    internal bool ContainsFeatures(WorldPoint at)
    {
        int count = 0;
        foreach (var rows in Nearby(CellAt(SeatMapFeatures.ImagePoint(at, 2048))))
            if ((count += rows.Count) >= 30) return true;
        return false;
    }

    internal static (int X, int Y) CellAt(Point2f point)
    {
        if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) ||
            point.X < 0 || point.Y < 0 || point.X >= 22 * 2048 || point.Y >= 19 * 2048)
            throw new InvalidDataException("地图分块坐标超出范围。");
        return ((int)point.X / Cell, (int)point.Y / Cell);
    }

    private Loaded Load(Tile tile)
    {
        lock (cacheGate) return LoadLocked(tile);
    }

    private Loaded LoadLocked(Tile tile)
    {
        var key = (tile.X, tile.Y);
        if (cache.TryGetValue(key, out var hit)) return cache[key] = hit with { Stamp = ++stamp };
        var block = tile.Data;
        var bytes = Read(root, block.Hash, CacheLimit / 2, block.Length);
        var cells = new Dictionary<(int,int), List<Row>>();
        for (int i = 0; i < bytes.Length; i += Stride)
        {
            var p = new Point2f(BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i)),
                BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i + 4)));
            var cell = CellAt(p);
            if ((cell.X / Side, cell.Y / Side) != key) throw new InvalidDataException("特征点不属于当前区域。");
            if (!cells.TryGetValue(cell, out var rows)) cells.Add(cell, rows = []);
            rows.Add(new Row(p, bytes, i + 8));
        }
        while (LoadedBytes + bytes.Length > CacheLimit)
        {
            var oldest = cache.MinBy(entry => entry.Value.Stamp);
            LoadedBytes -= oldest.Value.Size;
            cache.Remove(oldest.Key);
        }
        LoadedBytes += bytes.Length;
        Reads++;
        return cache[key] = new Loaded(cells, bytes.Length, ++stamp);
    }

    internal void VerifyAll(CancellationToken ct = default)
    {
        foreach (var tile in tiles.Values)
        {
            ct.ThrowIfCancellationRequested();
            Load(tile);
        }
    }

    internal IEnumerable<List<Row>> Nearby((int X, int Y) cell)
    {
        // Preserve the original 7 x 7 cell traversal even across tile boundaries.
        (int,int) last = (-1,-1);
        Loaded? current = null;
        for (int y = Math.Max(0,cell.Y - 3); y <= cell.Y + 3; y++)
            for (int x = Math.Max(0,cell.X - 3); x <= cell.X + 3; x++)
            {
                var key = (x / Side, y / Side);
                if (last != key)
                {
                    last = key;
                    current = tiles.TryGetValue(key, out var tile) ? Load(tile) : null;
                }
                if (current != null && current.Cells.TryGetValue((x,y), out var rows)) yield return rows;
            }
    }
}
