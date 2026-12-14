using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SoulLink.CoopSeat;

internal sealed class GuestScriptAssets(string workerRoot)
{
    internal const string Recognition = GuestScriptResources.Recognition;
    internal const string MainUi = Recognition + "MainUI.png";
    internal const string LeaveTeam = Recognition + "leaveTeam.png";
    private const string Targets = GuestScriptResources.Targets;
    private readonly string _root = Path.GetFullPath(Path.Combine(workerRoot, GuestScriptResources.DirectoryName));

    private static readonly (string Path, string Hash)[][] Routes =
    [
        [
            ("assets/ArtifactsPath/度假村/占位/纳塔-度假村多人狗粮踩点.json", "547106A22EEA3E14BA68E7F5A5B66E141DE8303C43350D3E2B5C102549585B82"),
            ("assets/ArtifactsPath/度假村/占位/纳塔-度假村多人狗粮踩点1.json", "5FB529DD37252409CDE602CCA06F4A21BF2F3E5EC92BC253CE0C4E232681B7B2"),
            ("assets/ArtifactsPath/度假村/占位/纳塔-度假村多人狗粮踩点2.json", "BAE6C86C91F9F0CC1F28CE972B046348196EAE57417329BF5C110E78F20FBFC5")
        ],
        [
            ("assets/ArtifactsPath/智障厅/占位/须弥-智障厅多人狗粮踩点.json", "64891D586787F3B09D470A970777BDE704DE3D08A881F94BB4D8FCE783A65371"),
            ("assets/ArtifactsPath/智障厅/占位/须弥-智障厅多人狗粮踩点2.json", "DF3D607B552A58A1837AF58BBB8178C219920E5261A89AD23FDF771CA83EDC3C")
        ],
        [
            ("assets/ArtifactsPath/踏鞴砂/占位/稻妻-踏鞴砂多人狗粮踩点.json", "53C2DBD62327C6DBE9F467B4AC3457848DF05319EAF659A7B786346743BFB0A3"),
            ("assets/ArtifactsPath/踏鞴砂/占位/稻妻-踏鞴砂多人狗粮踩点2.json", "5529E84BB432680DFE79FFF89EB856FE5F6962B1298B9586C73F6122C146893B")
        ]
    ];

    internal static readonly string[] RouteFolders =
        ["assets/ArtifactsPath/度假村/占位", "assets/ArtifactsPath/智障厅/占位", "assets/ArtifactsPath/踏鞴砂/占位"];

    internal string ReadSource()
    {
        var bytes = GuestScriptResources.ReadChecked(Resolve(GuestScriptResources.Script), GuestScriptResources.ScriptHash);
        return new UTF8Encoding(false, true).GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    internal byte[] ReadImage(string input)
    {
        string path = Normalize(input);
        if (GuestScriptResources.Images.TryGetValue(path, out var hash))
            return GuestScriptResources.ReadChecked(Resolve(path), hash);
        throw new InvalidDataException("识图文件不在团购脚本允许的资源范围内。");
    }

    internal string[] List(string input)
    {
        string path = Normalize(input);
        if (path == "targets") return [];
        int routeIndex = Array.IndexOf(RouteFolders, path);
        if (routeIndex >= 0) return Routes[routeIndex].Select(item => Display(item.Path)).ToArray();
        if (path != Targets)
            throw new InvalidDataException("目录不在团购脚本允许的资源范围内。");
        return GuestScriptResources.Images.Keys.Where(item => item.StartsWith(Targets + "/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).Select(Display).ToArray();
    }

    internal bool IsDirectory(string input) => Normalize(input) == Targets;

    internal int RouteCount(int position) => Routes[position - 2].Length;

    // Only the reviewed 2P resort introduction has a redundant first teleport.
    // Bind the exception to the exact bytes parsed by navigation, never a filename.
    internal static bool IsResortIntro(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)) == Routes[0][0].Hash;

    internal static bool IsHallGlide(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)) == Routes[1][1].Hash;

    internal (string Path, double X, double Y)[] TestRoutes(int position)
    {
        if (position is < 2 or > 4) throw new InvalidDataException();
        return Routes[position - 2].Select((item, index) =>
        {
            using var stream = OpenRoute(item.Path, position, index, out var x, out var y);
            SeatRoute.Read(stream.Name, "");
            return (stream.Name, x, y);
        }).ToArray();
    }

    internal (string Path, double X, double Y)[] SoloRoutes(int position)
    {
        // Verify every signed segment before selecting the solo route.
        var routes = TestRoutes(position);
        if (position == 2) return routes[^1..];
        if (routes.Length != 2) return routes;
        var intro = SeatRoute.Read(routes[0].Path, "");
        var start = SeatRoute.Read(routes[1].Path, "")[0];
        return intro is [
            { Type: "teleport", Action: "" },
            { Type: "orientation", Action: "log_output", SyncPoint: "" },
            { Type: "path", Action: "", SyncPoint: "" }] &&
            intro[1].Point == intro[2].Point && start.Type == "teleport" &&
            start.Action == "" && start.Point == intro[0].Point ? routes[1..] : routes;
    }

    internal FileStream OpenRoute(string input, int position, int index, out double x, out double y)
    {
        string path = Normalize(input);
        var route = Routes[position - 2][index];
        if (path != route.Path) throw new InvalidDataException("占位路线不符合当前游戏队伍编号和原路线顺序。");
        var stream = File.Open(Resolve(path), FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(route.Hash, StringComparison.Ordinal))
                throw new InvalidDataException($"团购路线资源校验失败（{Path.GetFileName(path)}）。");
            stream.Position = 0;
            using var document = JsonDocument.Parse(stream);
            var points = document.RootElement.GetProperty("positions");
            var last = points[points.GetArrayLength() - 1];
            x = last.GetProperty("x").GetDouble();
            y = last.GetProperty("y").GetDouble();
            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static int WheelDelta(string input) => Normalize(input) switch
    {
        "assets/滚轮上翻.json" => 120,
        "assets/滚轮下翻.json" => -120,
        _ => throw new InvalidDataException("未识别的团购滚轮资源。")
    };

    internal static string Normalize(string path) => path.Replace('\\', '/');
    private static string Display(string path) => path.Replace('/', '\\');

    private string Resolve(string relativePath)
    {
        string current = _root;
        for (var folder = new DirectoryInfo(_root); folder is not null; folder = folder.Parent)
            CheckPath(folder.FullName);
        foreach (string component in relativePath.Split('/'))
        {
            if (component is "" or "." or ".." || component.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                component.EndsWith('.') || component.EndsWith(' '))
                throw new InvalidDataException("团购资源路径格式错误。");
            current = Path.Combine(current, component);
            CheckPath(current);
        }
        return current;
    }

    private static void CheckPath(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("团购资源路径含有重解析点。");
    }

}
