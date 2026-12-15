using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal static class SharedReviewedMapCheck
{
    internal static async Task RunAsync(CancellationToken ct)
    {
        var directory = Directory.CreateTempSubdirectory("SoulLink-shared-map-test-");
        try { await CheckAsync(directory.FullName, ct); }
        finally
        {
            foreach (var file in directory.GetFiles()) file.Delete();
            directory.Delete();
        }
    }

    private static async Task CheckAsync(string folder, CancellationToken ct)
    {
        using var author = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var reviewer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var me = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        using var control = new AnonymousPipeServerStream(PipeDirection.Out);
        using var controlInput = new AnonymousPipeClientStream(PipeDirection.In, control.ClientSafePipeHandle);
        using var reader = new StreamReader(controlInput);
        using var writer = new StreamWriter(control) { AutoFlush = true };
        byte[] authorKey = author.ExportSubjectPublicKeyInfo(), reviewKey = reviewer.ExportSubjectPublicKeyInfo();

        static string Sign(ECDsa key, byte[] bytes) => Convert.ToBase64String(key.SignData(bytes, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        MapPack.Block Save(byte[] bytes)
        {
            var block = new MapPack.Block(MapPack.Digest(bytes), bytes.Length);
            File.WriteAllBytes(Path.Combine(folder, MapPack.FileName(block.Hash)), bytes);
            return block;
        }

        var point = new WorldPoint(10, 20);
        var away = new WorldPoint(14000, 10000);
        MapPack.Tile Tile(WorldPoint at, byte marker)
        {
            var image = SeatMapFeatures.ImagePoint(at, 2048);
            var cell = MapPack.CellAt(image);
            byte[] rows = new byte[32 * MapPack.Stride];
            for (int i = 0; i < 32; i++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(rows.AsSpan(i * MapPack.Stride), image.X);
                BinaryPrimitives.WriteSingleLittleEndian(rows.AsSpan(i * MapPack.Stride + 4), image.Y);
            }
            rows[^1] = marker;
            return new MapPack.Tile(cell.X / MapPack.Side, cell.Y / MapPack.Side, Save(rows));
        }
        MapPack.Block Catalog(int other) => Save(System.Text.Encoding.UTF8.GetBytes($$"""
            {"data":[{"mapName":"Teyvat","points":[
              {"type":"TeleportWaypoint","country":"璃月","position":[20,0,10],"tranPosition":[20,0,10]},
              {"type":"TeleportWaypoint","country":"璃月","position":[200,0,{{other}}],"tranPosition":[200,0,{{other}}]}]}]}
            """));
        string Index(MapPack.Block tp, MapPack.Tile tile) =>
            Save(JsonSerializer.SerializeToUtf8Bytes(new MapPack.Index(MapPack.Format, tp, [tile]))).Hash;
        void Approve(string digest, bool valid = true)
        {
            var entry = new MapPackApproval.Entry(MapPackApproval.Format, MapPackApproval.Author, digest,
                Convert.ToBase64String(authorKey), Sign(author, MapPackApproval.AuthorMessage(digest)),
                valid ? Sign(reviewer, MapPackApproval.ReviewMessage(digest, MapPack.Digest(authorKey))) :
                    Convert.ToBase64String(new byte[64]));
            var incoming = Path.Combine(folder, "incoming.json");
            File.WriteAllBytes(incoming, JsonSerializer.SerializeToUtf8Bytes(entry, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            File.Move(incoming, Path.Combine(folder, MapPackApproval.FileName), overwrite: true);
        }

        var firstCatalog = Catalog(200);
        var secondCatalog = Catalog(201);
        string oldIndex = Index(firstCatalog, Tile(point, 1));
        string newIndex = Index(secondCatalog, Tile(point, 2));
        Approve(oldIndex);
        var reviewed = new ReviewedMapCache(() => (folder, MapPackApproval.Read(folder, reviewKey)));
        var resources = new SharedResources(new MapPack(folder, Index(firstCatalog, Tile(away, 3))), reviewed);
        var server = Task.Run(() => Coordinator.ServeAsync(reader, resources));
        async Task<SharedCompute> Join()
        {
            var pipe = "SoulLinkShared-" + Guid.NewGuid().ToString("N");
            await writer.WriteLineAsync($"{pipe} {me.Id} {me.SessionId} {identity.User!.Value}");
            return await SharedCompute.ConnectAsync(new(me.Id, pipe), ct);
        }
        async Task WaitForGenerations(int count)
        {
            var watch = Stopwatch.StartNew();
            while (reviewed.Observed.Active != count && watch.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(20, ct);
            Require(reviewed.Observed.Active == count, "reviewed generation did not release");
        }

        SeatWaypoint[] nodes = [new(1, point, "teleport", "walk", "", "", 0, []),
            new(2, new(11, 21), "target", "walk", "", "", 0, [])];
        void Probe(SharedCompute client)
        {
            using var map = client.ReviewedMap(folder);
            Require(map.ContainsFeatures(point), "approved geometry missing");
            using var blank = new Mat(212, 212, MatType.CV_8UC1, Scalar.Black);
            Require(map.Locate(blank, blank, point) == null, "blank frame matched");
        }

        try
        {
            using var one = await Join();
            using var two = await Join();
            var catalogs = await Task.WhenAll(Task.Run(() => one.OpenReviewedMap(nodes, ct)),
                Task.Run(() => two.OpenReviewedMap(nodes, ct))).WaitAsync(ct);
            Require(catalogs.All(catalog => catalog == firstCatalog), "both lanes must pin the same approval");
            Require(one.OpenReviewedMap(nodes, ct) == null, "a registered lane could replace its scope");
            Probe(one);
            Probe(two);
            using (var fromOld = one.ReviewedMap(folder))
                Require(fromOld.ContainsFeatures(away), "scope excursions must use the legacy map");
            Require(reviewed.Observed == (1, 1, 1, 1), "same digest loaded twice or out-of-route tile decoded");

            Approve(newIndex);
            using var three = await Join();
            Require(three.OpenReviewedMap(nodes, ct) == secondCatalog, "fresh lane did not pick new approval");
            Probe(three);
            one.Dispose();
            Probe(two);
            Require(reviewed.Observed == (2, 2, 2, 2), "previous generation did not survive another lane closing");
            two.Dispose();
            await WaitForGenerations(1);
            Probe(three);

            Approve(newIndex, valid: false);
            using var rejected = await Join();
            Require(rejected.OpenReviewedMap(nodes, ct) == null, "invalid review accepted");
            using (var legacy = rejected.Map(2048))
                Require(legacy.ContainsFeatures(away), "legacy fallback after invalid review was lost");
            three.Dispose();
            await WaitForGenerations(0);
        }
        finally
        {
            writer.Dispose();
            await server.WaitAsync(ct);
        }
        Console.WriteLine("Reviewed maps: two real lanes share one index/matcher/tile, pin across rotation and fall back safely.");
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidDataException(detail);
    }
}
