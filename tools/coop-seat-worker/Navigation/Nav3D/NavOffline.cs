using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SoulLink.CoopSeat;

// Available only in offline replay builds. An audit exit code has no path to
// the executor. The JSON is a diagnostic report, never a trusted route cache.
internal static class NavOffline
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        IncludeFields = true,
        Encoder = JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.BasicLatin,
            System.Text.Unicode.UnicodeRanges.CjkUnifiedIdeographs),
        Converters = { new JsonStringEnumConverter() }
    };

    internal static int Run(string[] args)
    {
        if (args is ["--preview-nav3d", var reportPath, var catalogPath, var meshPath, var output, .. var originals])
        {
            try { return NavExhibit.Write(reportPath, catalogPath, meshPath, output, originals); }
            catch (Exception e) when (IsInputError(e) || e is KeyNotFoundException or InvalidOperationException)
            {
                Console.Error.WriteLine($"不能导出三维预览 · {e.Message}");
                return 2;
            }
        }
        if (args is ["--verify-nav3d"])
        {
            try
            {
                NavAnchorTests.Run();
                NavActionTests.Run();
                NavSurfaceTests.Run();
                NavSpaceMapTests.Run();
                NavDirectionTests.Run();
                NavExteriorTests.Run();
                NavClimbTests.Run();
                NavFallTests.Run();
                NavAirTests.Run();
                NavMatcherTests.Run();
                NavCompilerTests.Run();
                NavSourceAudit.Verify();
                Console.WriteLine("Nav3D OK · anchors, exterior, steps, scripts, climb, air, fall, XY replay, compiler, saved geometry and collision sources");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }
        if (args is ["--build-nav3d-map", var rawFolder, var outputFolder])
        {
            try { return NavMapBuild.Run(rawFolder, outputFolder); }
            catch (Exception e) when (IsInputError(e))
            {
                Console.Error.WriteLine($"地图制作失败 · {e.Message}");
                return 2;
            }
        }
        if (args is ["--trace-nav3d", var report, var mapRoot, .. var compiled] && compiled.Length <= 1)
        {
            try { return NavSourceAudit.Run(report, mapRoot, compiled.SingleOrDefault()); }
            catch (Exception e) when (IsInputError(e))
            {
                Console.Error.WriteLine($"碰撞来源无法核对 · {e.Message}");
                return 2;
            }
        }
        if (args is ["--replay-nav3d", var audit, var original, var fixes, var speed, var xyError])
        {
            try { return Replay(audit, original, fixes, speed, xyError); }
            catch (Exception e) when (IsInputError(e))
            {
                Console.Error.WriteLine($"回放输入不可用 · {e.Message}");
                return 2;
            }
        }
        // Old offline commands included a role before the tolerance. Keep the
        // syntax readable without allowing a role to change the spatial route.
        if (args is ["--inspect-nav3d", _, _, var legacy, _, _, ..] &&
            !float.TryParse(legacy, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            args = [.. args[..3], .. args[4..]];
        if (args is not ["--inspect-nav3d", var tp, var exterior, var metres, .. var files] ||
            files.Length == 0 || !float.TryParse(metres, NumberStyles.Float, CultureInfo.InvariantCulture,
                out float tolerance) || !float.IsFinite(tolerance) || tolerance < 0)
        {
            Console.Error.WriteLine("--inspect-nav3d tp.json exterior.slm anchorToleranceMetres route.json [...]");
            Console.Error.WriteLine("--build-nav3d-map mapWorkDirectory newMapDirectory");
            Console.Error.WriteLine("--trace-nav3d audit.jsonl mapWorkDirectory [newMapDirectory]");
            Console.Error.WriteLine("--replay-nav3d audit.jsonl route.json observations.csv maxSpeed xyToleranceMetres");
            return 2;
        }
        try
        {
            byte[] catalogBytes = File.ReadAllBytes(tp);
            var catalog = new NavAnchorCatalog(catalogBytes);
            using var input = File.OpenRead(exterior);
            string meshHash = Convert.ToHexString(SHA256.HashData(input));
            input.Position = 0;
            var surface = NavSurface.Read(input);
            var compiler = new NavCompiler(catalog, surface, tolerance);
            var profile = new
            {
                Format = "Nav3D.RouteAudit.2", Movement = "Shared", AnchorToleranceMetres = tolerance,
                Catalog = Convert.ToHexString(SHA256.HashData(catalogBytes)), Exterior = meshHash
            };
            bool complete = true;
            foreach (string file in files)
            {
                int node = 0;
                try
                {
                    byte[] bytes = File.ReadAllBytes(file);
                    var nodes = SeatRoute.ParseNavFile(bytes, out bool conditional, id => node = id, out var retries);
                    var encoded = JsonSerializer.SerializeToUtf8Bytes(compiler.Compile(nodes), Json);
                    var route = JsonSerializer.Deserialize<NavRoute>(encoded, Json)!;
                    NavVerifier.CheckPrefixes(route, nodes, catalog, surface, tolerance);
                    if (!route.GroundGeometryComplete) complete = false;
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        File = Path.GetFileName(file), Source = Convert.ToHexString(SHA256.HashData(bytes)),
                        Profile = profile, Route = route,
                        ConditionalScripts = conditional, RecognitionRetryNodes = retries,
                        ApproachDiagnostics = NavApproach.Inspect(nodes, route, surface),
                        IsolatedDiagnostics = NavProbe.Inspect(nodes, route, surface).ToArray(),
                        Nodes = nodes.Select(n => new
                        {
                            n.Id, n.Type, n.Point, n.Mode, n.Action, n.SyncPoint,
                            n.LandingDelaySpecified, n.LandingDelay, n.Strategy, CommonCommands = n.Commands
                        })
                    }, Json));
                }
                catch (Exception e) when (IsInputError(e))
                {
                    complete = false;
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        File = Path.GetFileName(file), NodeId = node, Error = e.Message
                    }, Json));
                }
            }
            return complete ? 0 : 1;
        }
        catch (Exception e) when (IsInputError(e))
        {
            Console.Error.WriteLine($"三维输入不可用 · {e.Message}");
            return 2;
        }
    }

    // Offline diagnostics only. Read one matching source from the local report
    // and a stream of XY fixes. No collision data or historical Z is loaded.
    private static int Replay(string audit, string original, string fixes, string speed, string xyError)
    {
        using var bytes = File.OpenRead(original);
        string key = Convert.ToHexString(SHA256.HashData(bytes));
        NavRoute? route = null;
        foreach (var line in File.ReadLines(audit))
        {
            using var json = JsonDocument.Parse(line);
            var row = json.RootElement;
            if (!row.TryGetProperty("Source", out var hash) || hash.GetString() != key) continue;
            if (route != null || row.GetProperty("Profile").GetProperty("Format").GetString() != "Nav3D.RouteAudit.2")
                throw new InvalidDataException("报告重复或格式不兼容。");
            route = row.GetProperty("Route").Deserialize<NavRoute>(Json);
        }
        if (route == null || route.Sections.IsDefaultOrEmpty) throw new InvalidDataException("缺少匹配的原路线报告。");
        var sections = route.Sections.ToDictionary(s => s.TeleportNodeId);
        float maxSpeed = Number(speed), tolerance = Number(xyError);
        NavMatcher? matcher = null;
        int current = -1, lastNode = -1;
        bool any = false;
        foreach (var line in File.ReadLines(fixes))
        {
            // A missing observation has two empty coordinate columns.
            var fields = line.Split(',');
            if (fields.Length != 5) throw new InvalidDataException("需要毫秒、传送节点、当前节点、X、Y 五列。");
            long ms = long.Parse(fields[0], CultureInfo.InvariantCulture);
            int tp = int.Parse(fields[1], CultureInfo.InvariantCulture);
            int node = int.Parse(fields[2], CultureInfo.InvariantCulture);
            Vector2? xy = fields[3] == "" && fields[4] == "" ? null : new(Number(fields[3]), Number(fields[4]));
            if (!sections.TryGetValue(tp, out var s) || s.Geometry is not { } section || section.TeleportNodeId != tp)
                throw new InvalidDataException($"传送节点 {tp} 没有可回放的三维锚点。");
            if (matcher == null || current != tp || node == tp && lastNode != tp)
                matcher = new NavMatcher(section, maxSpeed, tolerance);
            var match = matcher.Observe(node, xy, ms);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                DiagnosticOnly = true, PartialRoute = !route.GroundGeometryComplete, XY = xy, Match = match
            }, Json));
            (current, lastNode, any) = (tp, node, true);
        }
        if (!any) throw new InvalidDataException("观测文件为空。");
        return 0;

        static float Number(string value) => float.TryParse(value, NumberStyles.Float,
            CultureInfo.InvariantCulture, out float n) && float.IsFinite(n) ? n :
            throw new InvalidDataException("回放输入数值无效。");
    }

    private static bool IsInputError(Exception e) => e is IOException or InvalidDataException or
        NotSupportedException or JsonException or KeyNotFoundException or FormatException or
        InvalidOperationException or UnauthorizedAccessException or ArgumentException or OverflowException;
}
