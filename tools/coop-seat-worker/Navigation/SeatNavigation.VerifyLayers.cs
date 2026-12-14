using System.IO.Compression;
using System.Text.Json;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal sealed partial class SeatNavigation
{
    internal static void VerifyLayeredMaps(string root)
    {
        var routes = new GuestScriptAssets(root).TestRoutes(3);
        var catalog = new SeatTeleportCatalog(root);
        var layer = SeatMapLayer.ScepterHall;
        var legs = routes.Select(route => SeatRoute.Read(route.Path, "万叶")).ToArray();
        var targets = legs.Select(leg => catalog.Resolve(leg[0].Point, false)).ToArray();
        if (targets.Length != 2 || targets[0] != targets[1] || targets[0].Layer != layer ||
            catalog.Resolve(SeatTeleportCatalog.Statue, false).Layer != null)
            throw new InvalidDataException("智障厅两段的锚点未绑定到同一地下图层。");

        var target = targets[0];
        using var archive = ZipFile.OpenRead(Path.Combine(root, "Assets/Map/Teyvat", PotMinimapPatch.FileName));
        using var index = archive.GetEntry(PotMinimapPatch.IndexName)!.Open();
        var patches = JsonSerializer.Deserialize<PotMinimapPatch[]>(index)!;
        const string alternate = "LayeredMap_3270502";
        double scale = 0.55;
        WorldPoint exit = legs[^1][^1].Point;
        var mini = new Point(SeatVision.MiniMap.X + SeatVision.MiniMap.Width / 2,
            SeatVision.MiniMap.Y + SeatVision.MiniMap.Height / 2);
        using var maps = new PotMinimapWeather(root, layer.Area);
        using var arrivalFrame = new Mat(240, 320, MatType.CV_8UC3, Scalar.Black);
        Paint(arrivalFrame, mini, layer.Arrival, target.Arrival, scale);
        using var alternateFrame = new Mat(240, 320, MatType.CV_8UC3, Scalar.Black);
        Paint(alternateFrame, mini, alternate, target.Arrival, scale);
        using var exitFrame = new Mat(240, 320, MatType.CV_8UC3, Scalar.Black);
        Paint(exitFrame, mini, layer.Arrival, exit, scale);
        if (!maps.HasLayer(target.Arrival, layer.Arrival) || !maps.HasLayer(target.Arrival, alternate) ||
            !maps.HasLayer(exit, layer.Arrival) || maps.HasLayer(exit, alternate) ||
            maps.Observe(arrivalFrame, target.Arrival, scale, 0, 12, 0) != null ||
            !Fits(maps.Observe(arrivalFrame, target.Arrival, scale, 0, 12, 190), target.Arrival, layer.Arrival) ||
            maps.Observe(alternateFrame, target.Arrival, scale, 0, 12, 380) != null ||
            !Fits(maps.Observe(alternateFrame, target.Arrival, scale, 0, 12, 570), target.Arrival, alternate) ||
            !Fits(maps.Find(exitFrame, exit, [scale], 0, 12), exit, layer.Arrival))
            throw new InvalidDataException("智障厅小地图双帧定位、相同坐标的错层识别或终点覆盖异常。");

        maps.Interrupt();
        Paint(arrivalFrame, mini, layer.Arrival, target.Arrival, 0.86);
        if (maps.Observe(arrivalFrame, target.Arrival, null, 0, 12, 1000) != null)
            throw new InvalidDataException("地下图层单帧提前确认。");
        Paint(arrivalFrame, mini, layer.Arrival, target.Arrival, 0.83);
        if (!Fits(maps.Observe(arrivalFrame, target.Arrival, null, 0, 12, 1200), target.Arrival, layer.Arrival))
            throw new InvalidDataException("传送结束小地图缩放后未能连续确认地下落点。");

        using var bigMap = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        var switchButton = new Point(1843, 505);
        var surfaceButton = new Point(1843, 435);
        using var vision = new GameTemplates(root);
        if (SeatTeleport.ReadLayerControls(vision, bigMap) != default)
            throw new InvalidDataException("地图地形被误识别成图层控件。");
        PaintButton("MapUndergroundSwitchButtonFastDrag.png", switchButton);
        PaintButton("MapUndergroundToGroundButtonFastDrag.png", surfaceButton);
        var controls = SeatTeleport.ReadLayerControls(vision, bigMap);
        if (controls.Switch != switchButton || controls.Surface != surfaceButton || !controls.Underground)
            throw new InvalidDataException("未识别地下图层与切回地表控件。");
        Cv2.Circle(bigMap, surfaceButton, 31, new Scalar(255, 210, 10), 3);
        controls = SeatTeleport.ReadLayerControls(vision, bigMap);
        if (!controls.SurfaceSelected || controls.Underground)
            throw new InvalidDataException("地表地图有地下控件时未识别地表高亮。");
        Console.WriteLine("3P layered teleport catalog, underground controls and minimap confirmed.");

        static bool Fits(PotMinimapWeather.Match? found, WorldPoint at, string expectedLayer) =>
            found is { } match && match.Layer == expectedLayer && match.Point.DistanceTo(at) <= 2;

        void Paint(Mat frame, Point center, string id, WorldPoint at, double zoom)
        {
            const int size = 156;
            var source = patches.Single(p => p.Area == layer.Area && p.Layer == id);
            using var data = new MemoryStream();
            using (var entry = archive.GetEntry(source.Image)!.Open()) entry.CopyTo(data);
            using var image = Cv2.ImDecode(data.ToArray(), ImreadModes.Grayscale);
            int width = (int)Math.Round(size * zoom * source.ScaleX);
            int height = (int)Math.Round(size * zoom * source.ScaleY);
            int x = (int)Math.Round((source.Left - at.X) * source.ScaleX - width / 2.0);
            int y = (int)Math.Round((source.Top - at.Y) * source.ScaleY - height / 2.0);
            using var patch = new Mat(image, new Rect(x, y, width, height));
            using var gray = new Mat();
            Cv2.Resize(patch, gray, new Size(size, size), interpolation: InterpolationFlags.Cubic);
            using var destination = new Mat(frame, new Rect(center.X - size / 2, center.Y - size / 2, size, size));
            Cv2.CvtColor(gray, destination, ColorConversionCodes.GRAY2BGR);
        }

        void PaintButton(string name, Point center)
        {
            var path = Path.Combine(root, "GameTask/QuickTeleport/Assets/1920x1080", name);
            using var button = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
            using var mask = new Mat();
            Cv2.InRange(button, new Scalar(0, 255, 0), new Scalar(0, 255, 0), mask);
            Cv2.BitwiseNot(mask, mask);
            using var where = new Mat(bigMap, new Rect(center.X - button.Width / 2,
                center.Y - button.Height / 2, button.Width, button.Height));
            button.CopyTo(where, mask);
        }
    }

    internal static bool VerifyLayeredMapFrames(string groundPath, string detailsPath, string undergroundPath)
    {
        var root = AppContext.BaseDirectory;
        var route = new GuestScriptAssets(root).SoloRoutes(3).Single();
        var first = SeatRoute.Read(route.Path, "万叶")[0];
        var target = new SeatTeleportCatalog(root).Resolve(first.Point, false);
        using var vision = new GameTemplates(root);
        using var ground = Load(groundPath);
        bool surface = SeatTeleport.ReadLayerControls(vision, ground).SurfaceSelected;
        return surface && Check(detailsPath, details: true) && Check(undergroundPath, details: false);

        bool Check(string path, bool details)
        {
            using var frame = Load(path);
            if (vision.Slider(frame) is not { } slider || !SeatTeleport.ReadLayerControls(vision, frame, details).Underground ||
                SeatTeleport.LocateHall(vision, frame, target, slider.Y, details) is not { } map) return false;
            var marker = map.ToScreen(SeatMapFeatures.ImagePoint(target.Marker, 256));
            var active = SeatTeleport.HallLayerBadge(frame, marker);
            var selected = details ? SeatTeleport.SelectionRing(frame, marker) :
                SeatTeleport.FindMarker(vision, frame, marker, target.Type) != null;
            Console.WriteLine($"underground={active} target=({marker.X},{marker.Y}) confirmed={selected}");
            return active && selected;
        }

        static Mat Load(string path) => Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
    }
}
