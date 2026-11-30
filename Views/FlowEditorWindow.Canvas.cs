using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoulLink.Controls;

namespace SoulLink.Views;

public partial class FlowEditorWindow
{
    private const double MinimumCanvasScale = 0.35;
    private const double MaximumCanvasScale = 2.5;
    private const double CanvasScaleStep = 1.16;
    private bool _canvasViewInitialized;
    private Point? _panStart;
    private double _panStartX;
    private double _panStartY;
    private bool _panning;

    private void ToggleMaximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void EditorWindow_StateChanged(object? sender, EventArgs e)
    {
        if (MaximizeIcon != null)
            MaximizeIcon.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
    }

    private void CanvasScroll_Loaded(object sender, RoutedEventArgs e)
    {
        if (_canvasViewInitialized) return;
        _canvasViewInitialized = true;
        CanvasScroll.ScrollToHorizontalOffset(CanvasBoard.Padding.Left);
        CanvasScroll.ScrollToVerticalOffset(CanvasBoard.Padding.Top);
    }

    private void CanvasScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Alt) == 0) return;
        e.Handled = true;
        if (_panning || Canvas.IsMouseCaptured) return;
        ScaleCanvasAt(e.GetPosition(CanvasBoard), CanvasScale.ScaleX * Math.Pow(CanvasScaleStep, e.Delta / 120.0));
    }

    private void ResetCanvasZoom_Click(object sender, RoutedEventArgs e) =>
        ScaleCanvasAt(CanvasScroll.TranslatePoint(ViewportCenter(), CanvasBoard), 1);

    private Point ViewportCenter() => new(CanvasScroll.ViewportWidth / 2, CanvasScroll.ViewportHeight / 2);

    private Point CanvasViewCenter()
    {
        var center = CanvasScroll.TranslatePoint(ViewportCenter(), Canvas);
        return new Point(Math.Max(20, center.X - FlowCanvas.NodeW / 2),
                         Math.Max(20, center.Y - FlowCanvas.NodeH / 2));
    }

    private void ScaleCanvasAt(Point anchor, double requestedScale)
    {
        double previousScale = CanvasScale.ScaleX;
        double scale = Math.Clamp(requestedScale, MinimumCanvasScale, MaximumCanvasScale);
        if (Math.Abs(previousScale - scale) < 0.001) return;

        double newX = CanvasScroll.HorizontalOffset + anchor.X * (scale - previousScale);
        double newY = CanvasScroll.VerticalOffset + anchor.Y * (scale - previousScale);
        SetCanvasScale(scale);
        CanvasScroll.ScrollToHorizontalOffset(newX);
        CanvasScroll.ScrollToVerticalOffset(newY);
    }

    private void SetCanvasScale(double scale)
    {
        CanvasScale.ScaleX = scale;
        CanvasScale.ScaleY = scale;
        CanvasScroll.UpdateLayout();
        CanvasZoomButton.Content = $"{scale:P0}";
    }

    private void ArrangeDiagram_Click(object sender, RoutedEventArgs e)
    {
        Rect bounds = Canvas.ArrangeDiagram();
        if (bounds.IsEmpty) return;

        // Leave the upper toolbar clear and fit the newly separated paths in view when possible.
        const double leftMargin = 24;
        const double topMargin = 66;
        const double bottomMargin = 24;
        double scale = Math.Clamp(Math.Min((CanvasScroll.ViewportWidth - leftMargin * 2) / bounds.Width,
                                          (CanvasScroll.ViewportHeight - topMargin - bottomMargin) / bounds.Height),
                                  MinimumCanvasScale, 1);
        SetCanvasScale(scale);
        CanvasScroll.ScrollToHorizontalOffset((CanvasBoard.Padding.Left + bounds.Left) * scale - leftMargin);
        CanvasScroll.ScrollToVerticalOffset((CanvasBoard.Padding.Top + bounds.Top) * scale - topMargin);
    }

    private void CanvasScroll_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Mouse.Captured != null) return;
        if (!ReferenceEquals(e.OriginalSource, Canvas) && !ReferenceEquals(e.OriginalSource, CanvasBoard)
            && e.OriginalSource is not ScrollContentPresenter) return;

        _panStart = e.GetPosition(CanvasScroll);
        _panStartX = CanvasScroll.HorizontalOffset;
        _panStartY = CanvasScroll.VerticalOffset;
    }

    private void CanvasScroll_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_panStart is not { } start) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            StopCanvasPan();
            return;
        }

        Vector delta = e.GetPosition(CanvasScroll) - start;
        if (!_panning)
        {
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            if (!CanvasScroll.CaptureMouse())
            {
                _panStart = null;
                return;
            }
            _panning = true;
            CanvasScroll.Cursor = Cursors.SizeAll;
            CanvasScroll.ForceCursor = true;
        }

        CanvasScroll.ScrollToHorizontalOffset(_panStartX - delta.X);
        CanvasScroll.ScrollToVerticalOffset(_panStartY - delta.Y);
        e.Handled = true;
    }

    private void CanvasScroll_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_panning) e.Handled = true;
        StopCanvasPan();
    }

    private void CanvasScroll_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, CanvasScroll)) StopCanvasPan();
    }

    private void StopCanvasPan()
    {
        _panStart = null;
        if (!_panning) return;
        _panning = false;
        CanvasScroll.ClearValue(CursorProperty);
        CanvasScroll.ForceCursor = false;
        if (CanvasScroll.IsMouseCaptured) CanvasScroll.ReleaseMouseCapture();
    }
}
