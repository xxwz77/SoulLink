using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

// No game window, session switching, capture or input. Exercise the production
// channels with overlapping clients, then verify native ownership after EOF.
internal static class SharedCheck
{
    internal static async Task<int> RunAsync(string? reference = null, string? directory = null, string? mapDigest = null)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ct = deadline.Token;
            await SharedReviewedMapCheck.RunAsync(ct);
            using var me = Process.GetCurrentProcess();
            using var identity = WindowsIdentity.GetCurrent();
            using var control = new AnonymousPipeServerStream(PipeDirection.Out);
            using var controlInput = new AnonymousPipeClientStream(PipeDirection.In, control.ClientSafePipeHandle);
            using var reader = new StreamReader(controlInput);
            using var writer = new StreamWriter(control) { AutoFlush = true };
            var pack = directory == null ? null : new MapPack(directory, mapDigest!);
            var pool = new SharedResources(pack);
            var serve = Task.Run(() => Coordinator.ServeAsync(reader, pool));
            async Task<SharedCompute> Join(int pid)
            {
                var name = "SoulLinkShared-" + Guid.NewGuid().ToString("N");
                await writer.WriteLineAsync($"{name} {pid} {me.SessionId} {identity.User!.Value}");
                return await SharedCompute.ConnectAsync(new(me.Id, name), ct);
            }
            try { using var wrong = await Join(me.Id + 1); throw new InvalidDataException("accepted wrong PID"); }
            catch (IOException) { }
            using var first = await Join(me.Id);
            using var second = await Join(me.Id);
            if (pool.Loads != (0, 0, 0, 0)) throw new InvalidDataException("eager resources");
            var identityHash = SharedResources.GlobalIdentity() ?? throw new InvalidDataException("missing global layer");
            using var mismatch = first.TryGlobal(identityHash[..64], new string('0',64));
            if (mismatch != null || pool.Loads.Global != 0) throw new InvalidDataException("unrelated map shared");
            using var matching = second.TryGlobal(identityHash[..64], identityHash[64..]);
            if (matching == null) throw new InvalidDataException("equivalent global layer not shared");
            var file = PotRoutes.Resolve(Path.Combine(GameVision.Assets, "routes"), "07");
            var original = SeatRoute.Read(file, "万叶");

            void Run(SharedCompute client, string taskId)
            {
                var route = client.Route(PotRoutes.Hashes[taskId], "万叶");
                var expected = taskId == "07" ? original : SeatRoute.Read(PotRoutes.Resolve(Path.Combine(GameVision.Assets, "routes"),taskId), "万叶");
                if (JsonSerializer.Serialize(route) != JsonSerializer.Serialize(expected))
                    throw new InvalidDataException("route serialization changed actions");
                route[0] = route[0] with { Id = -1 };
                using var map = client.Map(256);
                using var image = new Mat(270, 480, MatType.CV_8UC1, Scalar.Black);
                if (map.Locate(image, image, null) != null) throw new InvalidDataException("false match");
                using var mini = client.Map(2048);
                if (!mini.ContainsFeatures(SeatTeleportCatalog.Statue)) throw new InvalidDataException("missing features");
                using var crop = new Mat(82, 82, MatType.CV_8UC3, Scalar.White);
                _ = client.Portrait(crop);
            }
            await Task.WhenAll(Task.Run(() => Run(first,"07")), Task.Run(() => Run(second,"09"))).WaitAsync(ct);
            var reads = pack?.Reads;
            first.Dispose();
            Run(second,"09");
            if (pack != null && (reads == 0 || reads >= pack.Manifest.Tiles.Length || pack.Reads != reads))
                throw new InvalidDataException("unused or duplicated map blocks");
            if (pool.Loads != (1, 1, 1, 1)) throw new InvalidDataException("duplicated resources");
            var guests = new GuestScriptAssets(AppContext.BaseDirectory);
            var files = PotRoutes.Hashes.Keys.Select(id => PotRoutes.Resolve(Path.Combine(GameVision.Assets, "routes"), id))
                .Concat(Enumerable.Range(2, 3).SelectMany(i => guests.TestRoutes(i).Select(r => r.Path)));
            foreach (var path in files)
            {
                var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
                var plan = PotRoutes.Hashes.Values.Contains(digest) ? SoulRoute.Bundled(path) : null;
                foreach (var role in new[] { "", "万叶", "那维莱特", "茜特菈莉", "尼可" })
                {
                    var cached = JsonSerializer.Serialize(second.Route(digest, role));
                    if (cached != JsonSerializer.Serialize(SeatRoute.Read(path, role)) ||
                        plan != null && cached != JsonSerializer.Serialize(plan.Compile(role)))
                        throw new InvalidDataException("route parity failure");
                }
            }
            if (reference != null)
            {
                SeatNavigation.VerifyMapProjection(reference, second.Map(256));
                using var remote = second.Map(2048);
                SeatNavigation.VerifyMinimap(reference, remote);
                Console.WriteLine("Reference map projection and minimap localization passed.");
            }
            try { second.Route(new string('0', 64), ""); throw new InvalidDataException("accepted unknown route"); }
            catch (IOException) { }
            using var last = await Join(me.Id);
            Run(last,"07");
            writer.Dispose();
            if (await serve.WaitAsync(ct) != 0) throw new InvalidDataException();
            Console.WriteLine("Shared executor: isolated pipes, peer rejection, map/model sharing, route parity and EOF passed.");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
