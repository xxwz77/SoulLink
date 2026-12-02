using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using SoulLink.Services;

namespace SoulLink.Controls;

internal static class ModuleOrderDrag
{
    private const string DataFormat = "SoulLink.ModuleOrder";
    private const string HelpText = "拖动调整顺序，或按 Ctrl 加方向键移动";
    private sealed record Drag(string Region, string Id, string Marker);
    private static Drag? activeDrag;

    internal static void Attach(FrameworkElement item, string region, string id, Func<IReadOnlyList<string>> currentIds,
        Action? onChanged = null, Orientation orientation = Orientation.Horizontal)
    {
        item.AllowDrop = true;
        AutomationProperties.SetHelpText(item, HelpText);
        Point? press = null;
        DropLine? insertion = null;
        AdornerLayer? layer = null;
        bool horizontal = orientation == Orientation.Horizontal;

        void ClearInsertion()
        {
            if (insertion == null) return;
            layer?.Remove(insertion);
            insertion = null;
        }

        bool After(DragEventArgs args)
        {
            var cursor = args.GetPosition(item);
            return horizontal ? cursor.X >= item.ActualWidth / 2 : cursor.Y >= item.ActualHeight / 2;
        }

        Drag? IncomingDrag(DragEventArgs args)
        {
            var drag = activeDrag;
            return drag != null && drag.Region == region && drag.Id != id
                && Equals(args.Data.GetData(DataFormat, autoConvert: false), drag.Marker)
                && currentIds().Contains(drag.Id, StringComparer.Ordinal) ? drag : null;
        }

        item.PreviewMouseLeftButtonDown += (_, args) => press = args.GetPosition(item);
        item.PreviewMouseLeftButtonUp += (_, _) => press = null;
        item.PreviewMouseMove += (_, args) =>
        {
            if (args.LeftButton != MouseButtonState.Pressed) { press = null; return; }
            if (press is not { } start || activeDrag != null) return;
            var distance = args.GetPosition(item) - start;
            if (Math.Abs(distance.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(distance.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            press = null;
            var drag = new Drag(region, id, Guid.NewGuid().ToString("N"));
            activeDrag = drag;
            args.Handled = true;
            item.ReleaseMouseCapture();
            try { DragDrop.DoDragDrop(item, new DataObject(DataFormat, drag.Marker), DragDropEffects.Move); }
            finally { activeDrag = null; ClearInsertion(); }
        };
        item.PreviewDragOver += (_, args) =>
        {
            if (IncomingDrag(args) == null) { ClearInsertion(); return; }
            args.Effects = DragDropEffects.Move;
            args.Handled = true;
            layer ??= AdornerLayer.GetAdornerLayer(item);
            if (layer == null) return;
            if (insertion == null)
            {
                insertion = new DropLine(item, horizontal) { IsHitTestVisible = false };
                layer.Add(insertion);
            }
            insertion.After = After(args);
            insertion.InvalidateVisual();
        };
        item.PreviewDragLeave += (_, _) => ClearInsertion();
        item.Unloaded += (_, _) => { ClearInsertion(); layer = null; };
        item.PreviewDrop += (_, args) =>
        {
            ClearInsertion();
            if (IncomingDrag(args) is not { } drag) return;
            args.Handled = true;
            if (ModuleLayoutSettings.Move(region, drag.Id, id, After(args), currentIds())) onChanged?.Invoke();
        };
        item.PreviewKeyDown += (_, args) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            int offset = args.Key switch
            {
                Key.Left or Key.Up => -1,
                Key.Right or Key.Down => 1,
                _ => 0,
            };
            if (offset == 0) return;
            var ids = currentIds().ToArray();
            int position = Array.IndexOf(ids, id);
            if (position < 0) return;
            args.Handled = true;
            int next = position + offset;
            if (next >= 0 && next < ids.Length && ModuleLayoutSettings.Move(region, id, ids[next], offset > 0, ids))
                onChanged?.Invoke();
        };
    }

    private sealed class DropLine(FrameworkElement item, bool horizontal) : Adorner(item)
    {
        internal bool After { get; set; }

        protected override void OnRender(DrawingContext drawingContext)
        {
            var pen = new Pen(item.TryFindResource("DesktopAccent") as Brush ?? SystemColors.HighlightBrush, 3);
            if (horizontal)
            {
                double x = After ? item.ActualWidth + 2 : -2;
                drawingContext.DrawLine(pen, new Point(x, 0), new Point(x, item.ActualHeight));
            }
            else
            {
                double y = After ? item.ActualHeight + 2 : -2;
                drawingContext.DrawLine(pen, new Point(0, y), new Point(item.ActualWidth, y));
            }
        }
    }
}
