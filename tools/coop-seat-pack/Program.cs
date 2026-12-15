using System.Buffers.Binary;
using System.Text.Json;
using OpenCvSharp;
using SoulLink.CoopSeat;

if (args is ["--guest-assets", var guestSource, var workerOutput])
{
    var guestInput = Path.GetFullPath(guestSource);
    var guestOutput = Path.GetFullPath(workerOutput);
    RequireSeparateOutput(guestInput, guestOutput);
    CopyGuestRuntime(guestInput, guestOutput);
    return;
}
if (args.Length is not (2 or 3)) throw new ArgumentException(
    "SeatAssets [--guest-assets] <BetterGI 资源根目录> <worker 暂存目录> [已核对的盗罐路线目录]");
string source = Path.GetFullPath(args[0]), output = Path.GetFullPath(args[1]);
RequireSeparateOutput(source, output);
string mapOut = Path.Combine(output, "Assets/Map/Teyvat");
string routeOut = Path.Combine(output, "Assets/routes");
Directory.CreateDirectory(routeOut);
Directory.CreateDirectory(mapOut);
string recognition = Path.Combine(output, "Assets/RecognitionObject");
Directory.CreateDirectory(recognition);
void ScreenTemplate(string task, string name) =>
    File.Copy(Path.Combine(source, "GameTask", task, "Assets/1920x1080", name + ".png"),
        Path.Combine(recognition, name + ".png"));
foreach (var name in new[] { "enter_game", "choose_enter_game", "welkin_moon_logo" })
    ScreenTemplate("GameLoading", name);
ScreenTemplate("AutoSkip", "disabled_ui");
foreach (var name in new[] { "bag_food_unchecked", "bag_material_unchecked", "bag_weapon_unchecked",
    "party_btn_choose_view", "prompt_dialog_left_bottom_star", "btn_white_recover", "esc_mail_reward" })
    ScreenTemplate("Common/Element", name);
string tp = "GameTask/AutoTrackPath/Assets/tp.json";
Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(output, tp))!);
var anchors = new List<(double X, double Y)> { (2297.3, -823.8) };
const string quick = "GameTask/QuickTeleport/Assets/1920x1080/";
const string common = "GameTask/Common/Element/Assets/1920x1080/";
void CopyTemplate(string path)
{
    string dest = Path.Combine(output, path + ".png");
    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
    File.Copy(Path.Combine(source, path + ".png"), dest);
}
foreach (var name in new[]{"MapScaleButtonFastDrag","MapScaleButton","MapCloseButtonWhite","GoTeleport","StatueOfTheSeven","TeleportWaypoint",
    "MapUndergroundSwitchButton", "MapUndergroundSwitchButtonFastDrag",
    "MapUndergroundToGroundButton", "MapUndergroundToGroundButtonFastDrag"})
    CopyTemplate(quick + name);
foreach (var region in new[]{"liyue","daozhi","xumi","nata","nuodekalai","zhidong"})
    foreach (var suffix in new[]{"","b"}) CopyTemplate(quick + "switch/" + region + suffix);
foreach (var name in new[]{"paimon_menu","key_space","key_x"}) CopyTemplate(common + name);

var cells = new HashSet<(int, int)>();
int nodes = 0;
void Include(double x, double y)
{
    int u = (int)Math.Floor((32768 - 2*x)/512), v = (int)Math.Floor((24576 - 2*y)/512);
    for (int i = u-1; i <= u+1; i++)
        for (int j = v-1; j <= v+1; j++) cells.Add((i,j));
}
void IncludeRoute(string path)
{
    using var json = JsonDocument.Parse(File.ReadAllBytes(path));
    foreach (var point in json.RootElement.GetProperty("positions").EnumerateArray())
    {
        var x = point.GetProperty("x").GetDouble();
        var y = point.GetProperty("y").GetDouble();
        Include(x, y);
        if (point.GetProperty("type").GetString() == "teleport") anchors.Add((x,y));
        nodes++;
    }
}
var pots = args.Length == 3 ? Path.GetFullPath(args[2]) : Path.Combine(source, "GameTask/AutoHoeing/Assets/【额外狗粮】至冬-盗罐者");
foreach (string key in PotRoutes.Hashes.Keys)
{
    var file = PotRoutes.Resolve(pots, key);
    IncludeRoute(file);
    File.Copy(file, Path.Combine(routeOut, Path.GetFileName(file)));
}
foreach (var area in new[] { "度假村", "智障厅", "踏鞴砂" })
{
    var folder = Path.Combine(source, GuestScriptResources.DirectoryName, "assets/ArtifactsPath", area, "占位");
    var files = Directory.GetFiles(folder, "*多人狗粮踩点2.json");
    if (files.Length != 1) throw new InvalidDataException("占位路线数不符。");
    var bundled = Path.Combine(output, Path.GetRelativePath(source, folder));
    Directory.CreateDirectory(bundled);
    foreach (var file in files)
    {
        IncludeRoute(file);
        File.Copy(file, Path.Combine(bundled, Path.GetFileName(file)));
    }
}
// The four reviewed pot routes have 73 positions and the three final guest files have 18.
if (nodes != 73 + 18) throw new InvalidDataException("占位与盗罐路线节点数不符。");
// Preflight / recovery statue of the original guest script.
Include(2297.3, -823.8);
Include(-256.0605, 628.7695);
anchors.Add((-256.0605, 628.7695));
// Keep the two closest candidates for each request, preserving ambiguity detection.
using (var index = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(source, tp))))
{
    var points = index.RootElement.GetProperty("data").EnumerateArray()
        .Single(scene => scene.GetProperty("mapName").GetString() == "Teyvat")
        .GetProperty("points").EnumerateArray().ToArray();
    var required = anchors.SelectMany(a => points.OrderBy(p =>
        double.Hypot(p.GetProperty("position")[2].GetDouble()-a.X, p.GetProperty("position")[0].GetDouble()-a.Y))
        .Take(2)).Distinct().ToArray();
    File.WriteAllBytes(Path.Combine(output, tp), JsonSerializer.SerializeToUtf8Bytes(
        new { data = new[] { new { mapName = "Teyvat", points = required } } }));
    Console.WriteLine($"传送点目录保留 {required.Length}/{points.Length} 条。");
}
string maps = Path.Combine(source, "Assets/Map/Teyvat");
foreach (var ext in new[]{".kp.bin",".mat.png"})
{
    string file = "Teyvat_0_256_SIFT" + ext;
    File.Copy(Path.Combine(maps, file), Path.Combine(mapOut, file));
}
const string stem = "Teyvat_0_2048_SIFT";
byte[] records = File.ReadAllBytes(Path.Combine(maps, stem+".kp.bin"));
using var descriptors = Cv2.ImDecode(File.ReadAllBytes(Path.Combine(maps, stem+".mat.png")), ImreadModes.Grayscale);
if (descriptors.Rows * 28L != records.Length || descriptors.Cols != 128 || descriptors.Rows == 0)
    throw new InvalidDataException("地图关键点和描述子不一致。");

var keep = new List<int>();
using (var outputPoints = new FileStream(Path.Combine(mapOut, stem+".kp.bin"), FileMode.CreateNew))
{
    for (int i=0;i<descriptors.Rows;i++)
    {
        var point = records.AsSpan(i*28, 28);
        int x = (int)(BinaryPrimitives.ReadSingleLittleEndian(point)/512);
        int y = (int)(BinaryPrimitives.ReadSingleLittleEndian(point[4..])/512);
        if (!cells.Contains((x,y))) continue;
        keep.Add(i);
        outputPoints.Write(point);
    }
}
using var compact = new Mat(keep.Count,128,MatType.CV_8UC1);
for (int i=0;i<keep.Count;i++)
{
    using var src = descriptors.Row(keep[i]);
    using var dst = compact.Row(i);
    src.CopyTo(dst);
}
File.WriteAllBytes(Path.Combine(mapOut,stem+".mat.png"),compact.ImEncode(".png"));
Console.WriteLine($"{PotRoutes.Hashes.Count + 3} 条路线，{nodes} 个节点，小地图保留 {keep.Count}/{descriptors.Rows} 个特征点。");
CopyGuestRuntime(source, output);

static void RequireSeparateOutput(string source, string output)
{
    string relative = Path.GetRelativePath(source, output);
    if (!Path.IsPathFullyQualified(relative) && relative != ".." &&
        !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        throw new ArgumentException("团购资源暂存目录须位于 BetterGI 资源目录之外。");
}

static void CopyGuestRuntime(string source, string output)
{
    string scriptSource = Path.Combine(source, GuestScriptResources.DirectoryName);
    string scriptDestination = Path.Combine(output, GuestScriptResources.DirectoryName);
    var resourceFiles = GuestScriptResources.Images.Append(new(GuestScriptResources.Script, GuestScriptResources.ScriptHash))
        .Select(item => (Relative: item.Key, Bytes: GuestScriptResources.ReadChecked(Path.Combine(scriptSource, item.Key), item.Value)))
        .ToArray();

    foreach (var file in resourceFiles)
    {
        string target = Path.Combine(scriptDestination, file.Relative);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var stream = File.Open(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(file.Bytes);
    }
    Console.WriteLine($"已封装正式占位脚本及 {GuestScriptResources.Images.Count} 个识图资源。");
}
