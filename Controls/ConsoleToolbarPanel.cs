using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace SoulLink.Controls;

public sealed class ConsoleToolbarPanel : Panel
{
    // Keep room for a tab before moving the actions to a separate row.
    private const double MinimumTabViewport = 100;
    private bool _actionsBelowTabs;

    // The compact disconnected toolbar and live actions occupy the same slot.
    private UIElement CurrentActions => InternalChildren.Count == 4 && InternalChildren[3].Visibility == Visibility.Visible
        ? InternalChildren[3] : InternalChildren[2];

    protected override Size MeasureOverride(Size available)
    {
        if (InternalChildren.Count is not (3 or 4)) return base.MeasureOverride(available);
        var settings = InternalChildren[0];
        var tabs = InternalChildren[1];
        var actions = CurrentActions;
        var unconstrained = new Size(double.PositiveInfinity, available.Height);
        settings.Measure(unconstrained);
        var grouped = actions as ConsoleToolbarActions;
        if (grouped == null) actions.Measure(unconstrained);
        double naturalActionWidth = grouped == null ? actions.DesiredSize.Width : 0;

        // A short set of tabs only needs its actual width. Keep a useful scroll
        // viewport when there are more tabs than can fit.
        tabs.Measure(new Size(MinimumTabViewport, available.Height));
        double minimumTabs = tabs.DesiredSize.Width;
        double availableAfterSettings = Math.Max(0, available.Width - settings.DesiredSize.Width);
        double actionBudget = Math.Max(0, availableAfterSettings - minimumTabs);
        actions.Measure(new Size(actionBudget, available.Height));
        _actionsBelowTabs = actions.Visibility != Visibility.Collapsed &&
            (grouped?.RequiresOwnRow ?? naturalActionWidth + minimumTabs > availableAfterSettings);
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
        if (InternalChildren.Count is not (3 or 4)) return base.ArrangeOverride(finalSize);
        var settings = InternalChildren[0];
        var tabs = InternalChildren[1];
        var actions = CurrentActions;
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

public sealed class ConsoleToolbarActions : Panel
{
    private bool _showMore;

    internal bool RequiresOwnRow { get; private set; }

    protected override Size MeasureOverride(Size available)
    {
        if (InternalChildren.Count != 4) return base.MeasureOverride(available);
        var frequent = InternalChildren[0];
        var codec = (ConsoleToolbarCodecText)InternalChildren[1];
        var inline = InternalChildren[2];
        var more = InternalChildren[3];
        var unconstrained = new Size(double.PositiveInfinity, available.Height);
        frequent.Measure(unconstrained);
        inline.Measure(unconstrained);
        more.Measure(unconstrained);

        double inlineCodecWidth = available.Width - frequent.DesiredSize.Width - inline.DesiredSize.Width;
        codec.Measure(new Size(Math.Max(0, inlineCodecWidth), available.Height));
        _showMore = inlineCodecWidth < 0 || (codec.Visibility != Visibility.Collapsed && !codec.FitsAvailableWidth);
        var extra = _showMore ? more : inline;
        double remaining = Math.Max(0, available.Width - extra.DesiredSize.Width);
        if (_showMore)
            codec.Measure(new Size(Math.Max(0, remaining - frequent.DesiredSize.Width), available.Height));

        // A visible codec label must still have room for its compact form after
        // moving secondary actions into the overflow menu. Let the buttons wrap first.
        double reserve = _showMore && codec.Visibility == Visibility.Visible && !codec.FitsAvailableWidth
            ? Math.Min(96, remaining / 4) : 0;
        RequiresOwnRow = frequent.DesiredSize.Width + extra.DesiredSize.Width + reserve > available.Width;
        if (RequiresOwnRow)
        {
            frequent.Measure(new Size(Math.Max(0, remaining - reserve), available.Height));
            if (_showMore)
                codec.Measure(new Size(Math.Max(0, remaining - frequent.DesiredSize.Width), available.Height));
        }
        return new Size(frequent.DesiredSize.Width + codec.DesiredSize.Width + extra.DesiredSize.Width,
            Math.Max(codec.DesiredSize.Height, Math.Max(frequent.DesiredSize.Height, extra.DesiredSize.Height)));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (InternalChildren.Count != 4) return base.ArrangeOverride(finalSize);
        var frequent = InternalChildren[0];
        var codec = InternalChildren[1];
        var inline = InternalChildren[2];
        var more = InternalChildren[3];
        var shown = _showMore ? more : inline;
        var hidden = _showMore ? inline : more;
        // Hidden elements still report their natural size in the next measure.
        // An inactive group is absent from both keyboard navigation and UI Automation.
        var openMenu = (hidden as FrameworkElement)?.ContextMenu;
        var focused = hidden.IsKeyboardFocusWithin || openMenu?.IsKeyboardFocusWithin == true
            ? Keyboard.FocusedElement : null;
        if (openMenu?.IsOpen == true) openMenu.IsOpen = false;
        hidden.Visibility = Visibility.Hidden;
        shown.Visibility = Visibility.Visible;
        double extraWidth = Math.Min(shown.DesiredSize.Width, finalSize.Width);
        double frequentWidth = Math.Min(frequent.DesiredSize.Width, finalSize.Width - extraWidth);
        double codecWidth = Math.Min(codec.DesiredSize.Width, finalSize.Width - extraWidth - frequentWidth);
        frequent.Arrange(new Rect(0, 0, frequentWidth, finalSize.Height));
        codec.Arrange(new Rect(frequentWidth, 0, codecWidth, finalSize.Height));
        shown.Arrange(new Rect(frequentWidth + codecWidth, 0, extraWidth, finalSize.Height));
        hidden.Arrange(new Rect(0, 0, 0, 0));
        if (focused != null)
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (!shown.IsVisible || Keyboard.FocusedElement is UIElement { IsVisible: true } active &&
                    !ReferenceEquals(focused, active)) return;
                if (!shown.Focus()) shown.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            }, DispatcherPriority.Input);
        return finalSize;
    }
}
