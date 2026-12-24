using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SoulLink.RemoteClient;

public partial class MainWindow
{
    private const double OverlayInset = 12;
    private const double OverlayGap = 8;
    private Point? _toolbarPress;
    private Point _toolbarOrigin;
    private Point? _toolbarDragPosition;

    private void ConnectionOverlay_SizeChanged(object sender, SizeChangedEventArgs e)
        => PositionConnectionOverlay();

    private void PositionConnectionOverlay()
    {
        if (ConnectionOverlay is not { ActualWidth: > 0, ActualHeight: > 0 } area ||
            ConnectionToolbar is not { ActualWidth: > 0, ActualHeight: > 0 } toolbar || MenuPanel is null)
            return;

        var position = _toolbarDragPosition ?? new Point(
            area.ActualWidth - toolbar.ActualWidth - (_settings.ToolbarRight ?? OverlayInset),
            _settings.ToolbarTop ?? OverlayInset);
        position = ClampToolbarPosition(position);
        Canvas.SetLeft(toolbar, position.X);
        Canvas.SetTop(toolbar, position.Y);

        double menuLeft = position.X + toolbar.ActualWidth - MenuPanel.Width;
        Canvas.SetLeft(MenuPanel, ClampOverlayAxis(menuLeft, area.ActualWidth, MenuPanel.Width));
        ArrangeMoonStage(area, position);
        double below = position.Y + toolbar.ActualHeight + OverlayGap;
        double belowSpace = area.ActualHeight - below - OverlayInset;
        double aboveSpace = position.Y - OverlayGap - OverlayInset;
        bool openAbove = aboveSpace > belowSpace;
        double menuHeight = Math.Max(0, openAbove ? aboveSpace : belowSpace);
        MenuPanel.MaxHeight = menuHeight;
        Canvas.SetTop(MenuPanel, openAbove
            ? position.Y - OverlayGap - Math.Min(MenuPanel.ActualHeight, menuHeight)
            : below);
    }

    private Point ClampToolbarPosition(Point position) => new(
        ClampOverlayAxis(position.X, ConnectionOverlay.ActualWidth, ConnectionToolbar.ActualWidth),
        ClampOverlayAxis(position.Y, ConnectionOverlay.ActualHeight, ConnectionToolbar.ActualHeight));

    private static double ClampOverlayAxis(double position, double viewport, double content)
    {
        double inset = Math.Min(OverlayInset, Math.Max(0, (viewport - content) / 2));
        return Math.Clamp(position, inset, Math.Max(inset, viewport - content - inset));
    }

    private void ConnectionToolbar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _toolbarPress = e.GetPosition(ConnectionOverlay);
        _toolbarOrigin = new Point(Canvas.GetLeft(ConnectionToolbar), Canvas.GetTop(ConnectionToolbar));
    }

    private void ConnectionToolbar_MouseMove(object sender, MouseEventArgs e)
    {
        if (_toolbarPress is not { } press || e.LeftButton != MouseButtonState.Pressed) return;
        var movement = e.GetPosition(ConnectionOverlay) - press;
        if (_toolbarDragPosition is null)
        {
            if (Math.Abs(movement.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(movement.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            if (!ConnectionToolbar.CaptureMouse()) return;
        }

        _toolbarDragPosition = ClampToolbarPosition(_toolbarOrigin + movement);
        PositionConnectionOverlay();
        e.Handled = true;
    }

    private void ConnectionToolbar_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _toolbarPress = null;
        if (_toolbarDragPosition is null) return;
        e.Handled = true;
        SaveConnectionOverlayPosition();
        ConnectionToolbar.ReleaseMouseCapture();
    }

    private void ConnectionToolbar_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, ConnectionToolbar)) return;
        _toolbarPress = null;
        if (_toolbarDragPosition is not null) SaveConnectionOverlayPosition();
    }

    private void SaveConnectionOverlayPosition()
    {
        _settings.ToolbarRight = ConnectionOverlay.ActualWidth -
            Canvas.GetLeft(ConnectionToolbar) - ConnectionToolbar.ActualWidth;
        _settings.ToolbarTop = Canvas.GetTop(ConnectionToolbar);
        _toolbarDragPosition = null;
        _settings.Save();
    }
}
