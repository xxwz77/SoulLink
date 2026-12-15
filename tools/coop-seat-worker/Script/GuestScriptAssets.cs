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
            ("assets/ArtifactsPath/度假村/占位/纳塔-度假村多人狗粮踩点2.json", "BAE6C86C91F9F0CC1F28CE972B046348196EAE57417329BF5C110E78F20FBFC5")
        ],
        [
            ("assets/ArtifactsPath/智障厅/占位/须弥-智障厅多人狗粮踩点2.json", "DF3D607B552A58A1837AF58BBB8178C219920E5261A89AD23FDF771CA83EDC3C")
        ],
        [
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

    internal byte[] ReadReviewedRoute(string hash)
    {
        var route = Routes.SelectMany(group => group).FirstOrDefault(item => item.Hash == hash);
        if (route.Path == null) throw new InvalidDataException("未知占位路线。");
        return GuestScriptResources.ReadChecked(Resolve(route.Path), hash);
    }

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

    internal (string Path, double X, double Y)[] SoloRoutes(int position) => TestRoutes(position);

    internal sealed class RouteStream(string name, byte[] bytes) : MemoryStream(bytes, false)
    {
        internal string Name => name;
    }

    internal RouteStream OpenRoute(string input, int position, int index, out double x, out double y)
    {
        string path = Normalize(input);
        var route = Routes[position - 2][index];
        if (path != route.Path) throw new InvalidDataException("占位路线不符合当前游戏队伍编号和原路线顺序。");
        var full = Path.Combine(_root, path);
        var bytes = ExecutionData.Route(full) ?? GuestScriptResources.ReadChecked(Resolve(path), route.Hash);
        var stream = new RouteStream(full, bytes);
        try
        {
            using var document = SeatRoute.Document(bytes);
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
