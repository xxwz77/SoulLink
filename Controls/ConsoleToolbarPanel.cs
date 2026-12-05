using System;
using System.Windows;
using System.Windows.Controls;

namespace SoulLink.Controls;

public sealed class ConsoleToolbarPanel : Panel
{
    // Keep room for a tab before moving the actions to a separate row.
    private const double MinimumTabViewport = 100;
    private bool _actionsBelowTabs;

    protected override Size MeasureOverride(Size available)
    {
        if (InternalChildren.Count != 3) return base.MeasureOverride(available);
        var settings = InternalChildren[0];
        var tabs = InternalChildren[1];
        var actions = InternalChildren[2];
        var unconstrained = new Size(double.PositiveInfinity, available.Height);
        settings.Measure(unconstrained);
        actions.Measure(unconstrained);

        double minimumTabs = tabs.Visibility == Visibility.Collapsed ? 0 : MinimumTabViewport;
        double availableAfterSettings = Math.Max(0, available.Width - settings.DesiredSize.Width);
        _actionsBelowTabs = actions.Visibility != Visibility.Collapsed &&
            actions.DesiredSize.Width + minimumTabs > availableAfterSettings;
        if (_actionsBelowTabs) actions.Measure(available);

        double actionsBesideTabs = _actionsBelowTabs ? 0 : actions.DesiredSize.Width;
        tabs.Measure(new Size(Math.Max(0, availableAfterSettings - actionsBesideTabs), available.Height));
        double firstRowWidth = settings.DesiredSize.Width + tabs.DesiredSize.Width + actionsBesideTabs;
        double firstRowHeight = Math.Max(settings.DesiredSize.Height, tabs.DesiredSize.Height);
        return _actionsBelowTabs
            ? new Size(Math.Max(firstRowWidth, actions.DesiredSize.Width), firstRowHeight + actions.DesiredSize.Height)
            : new Size(firstRowWidth, Math.Max(firstRowHeight, actions.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (InternalChildren.Count != 3) return base.ArrangeOverride(finalSize);
        var settings = InternalChildren[0];
        var tabs = InternalChildren[1];
        var actions = InternalChildren[2];
        double settingsWidth = Math.Min(settings.DesiredSize.Width, finalSize.Width);
        double rightWidth = _actionsBelowTabs ? 0 : Math.Min(actions.DesiredSize.Width, finalSize.Width - settingsWidth);
        double firstRowHeight = _actionsBelowTabs
            ? Math.Max(settings.DesiredSize.Height, tabs.DesiredSize.Height) : finalSize.Height;

        settings.Arrange(new Rect(0, 0, settingsWidth, firstRowHeight));
        tabs.Arrange(new Rect(settingsWidth, 0, finalSize.Width - settingsWidth - rightWidth, firstRowHeight));
        actions.Arrange(_actionsBelowTabs
            ? new Rect(0, firstRowHeight, finalSize.Width, Math.Max(0, finalSize.Height - firstRowHeight))
            : new Rect(finalSize.Width - rightWidth, 0, rightWidth, firstRowHeight));
        return finalSize;
    }
}
