using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace SoulLink.Theme;

internal sealed class GlassReliefCache
{
    internal readonly record struct Plate(Rect Bounds, double Radius, int Pattern, CornerRadius? Corners = null);
    internal sealed record Scene(DrawingBrush Brush, GeometryGroup Mask);
    private readonly record struct MaterialKey(Size Size, double Radius, int Pattern, CornerRadius? Corners);

    private const int MaterialLimit = 128;
    private readonly Dictionary<MaterialKey, DrawingGroup> _materials = new();
    private readonly List<Plate> _lastPlates = new();
    private DesktopPalette? _palette;
    private Rect _bounds, _page;
    private Scene? _scene;

    internal Scene Compose(DesktopPalette palette, Rect bounds, Rect page, IReadOnlyList<Plate> plates)
    {
        if (_palette != palette)
        {
            _palette = palette;
            _materials.Clear();
            ClearScene();
        }
        if (_scene is { } previous && _bounds == bounds && _page == page && SamePlates(plates)) return previous;

        var drawing = new DrawingGroup();
        var mask = new GeometryGroup { FillRule = FillRule.Nonzero };
        using (var context = drawing.Open())
        {
            int firstPagePlate = 0;
            if (plates.Count != 0 && plates[0].Pattern < 0)
            {
                Draw(plates[0], context, palette);
                mask.Children.Add(new RectangleGeometry(plates[0].Bounds, plates[0].Radius, plates[0].Radius));
                firstPagePlate = 1;
            }
            var pageMask = new RectangleGeometry(page);
            context.PushClip(new RectangleGeometry(new Rect(page.X - 9, page.Y, page.Width + 18, page.Height + 10)));
            for (int i = firstPagePlate; i < plates.Count; i++)
            {
                var plate = plates[i];
                Draw(plate, context, palette);
                var glass = GlassMaterial.Outline(plate.Bounds, plate.Radius, plate.Corners);
                mask.Children.Add(page.Contains(plate.Bounds) ? glass : new CombinedGeometry(GeometryCombineMode.Intersect, glass, pageMask));
            }
            context.Pop();
        }
        var brush = new DrawingBrush(drawing)
        {
            ViewboxUnits = BrushMappingMode.Absolute, Viewbox = bounds,
            ViewportUnits = BrushMappingMode.Absolute, Viewport = bounds
        };
        brush.Freeze();
        mask.Freeze();
        _bounds = bounds;
        _page = page;
        _lastPlates.Clear();
        _lastPlates.AddRange(plates);
        return _scene = new(brush, mask);
    }

    internal void ClearScene()
    {
        _scene = null;
        _lastPlates.Clear();
    }

    private bool SamePlates(IReadOnlyList<Plate> plates)
    {
        if (plates.Count != _lastPlates.Count) return false;
        for (int i = 0; i < plates.Count; i++)
            if (_lastPlates[i] != plates[i]) return false;
        return true;
    }

    private void Draw(Plate plate, DrawingContext context, DesktopPalette palette)
    {
        var key = new MaterialKey(plate.Bounds.Size, plate.Radius, plate.Pattern, plate.Corners);
        if (!_materials.TryGetValue(key, out var material))
        {
            // Resizing can generate many intermediate sizes. Bound the cache per window.
            if (_materials.Count >= MaterialLimit) _materials.Clear();
            material = new DrawingGroup();
            using (var drawing = material.Open()) GlassMaterial.Draw(drawing, new Rect(key.Size), key.Radius, palette, key.Pattern, key.Corners);
            material.Freeze();
            _materials.Add(key, material);
        }
        context.PushTransform(new TranslateTransform(plate.Bounds.X, plate.Bounds.Y));
        context.DrawDrawing(material);
        context.Pop();
    }
}
