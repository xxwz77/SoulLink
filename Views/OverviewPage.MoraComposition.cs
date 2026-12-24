using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class OverviewPage
{
    private sealed record MoraPartRow(int IconIndex, string Label, ImageSource Icon, string Tint, string Summary, string Share,
        double Progress, string EliteTiers);
    private static readonly (string Icon, string Tint, Int32Rect Bounds)[] MoraPartStyles =
    [
        ("ruin_guard", "#D9A43A", Int32Rect.Empty),
        ("hilichurl", "#9B7BD8", Int32Rect.Empty),
        ("luxurious_chest", "#E8A23D", new(20, 18, 225, 230)),
        ("ceramic_jar", "#C47A50", new(60, 29, 140, 215)),
        ("commission", "#5F9A83", Int32Rect.Empty),
        ("sanctifying_elixir", "#AD825A", new(49, 15, 163, 230)),
        ("fragile_resin", "#6185BA", new(33, 32, 198, 195)),
        ("mora", "#6C8EBF", Int32Rect.Empty)
    ];
    private static readonly Lazy<BitmapSource[]> MoraPartIcons = new(() => MoraPartStyles.Select(style =>
    {
        var bitmap = new BitmapImage(new Uri($"pack://application:,,,/SoulLink;component/Assets/Mora/{style.Icon}.png"));
        BitmapSource icon = style.Bounds.IsEmpty ? bitmap : new CroppedBitmap(bitmap, style.Bounds);
        icon.Freeze();
        return icon;
    }).ToArray());
    private string? _moraPopupAccount;
    private DailyMoraLedger.Composition? _moraPopupData;
    private Label? _moraCompositionAnchor;
    private Window? _moraCompositionOwner;
    private DispatcherOperation? _moraCompositionLayout;
    private Rect _moraCompositionAnchorBounds = Rect.Empty;
    private Rect _moraCompositionPanelBounds = Rect.Empty;
    private Size _moraCompositionViewport;
    private bool _moraCompositionKeyboard;
    private bool _restoringMoraCompositionFocus;
    private bool IsMoraCompositionOpen => MoraCompositionOverlay.Visibility == Visibility.Visible;

    private void MoraCompositionAnchor_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is Label anchor) OpenMoraComposition(anchor, keyboard: false);
    }

    private void MoraCompositionAnchor_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // The amount is a read-only hover target inside a selectable ListBox row.
        if (e.ChangedButton is MouseButton.Left or MouseButton.Right) e.Handled = true;
    }

    private void MoraCompositionAnchor_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_restoringMoraCompositionFocus && sender is Label anchor && ReferenceEquals(e.NewFocus, anchor))
            OpenMoraComposition(anchor, keyboard: true);
    }

    private void MoraCompositionAnchor_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!IsMoraCompositionOpen || !ReferenceEquals(sender, _moraCompositionAnchor)) return;
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseMoraComposition(restoreFocus: false);
        }
        else if (e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None)
        {
            _moraCompositionKeyboard = true;
            e.Handled = CloseMoraCompositionButton.Focus();
        }
    }

    private void OpenMoraComposition(Label anchor, bool keyboard)
    {
        if (!IsVisible || anchor.DataContext is not AccountRow row) return;
        if (_moraPopupAccount == row.Id)
        {
            _moraCompositionKeyboard |= keyboard;
            _moraCompositionAnchor = anchor;
            QueueMoraCompositionLayout();
            return;
        }

        CloseMoraComposition(restoreFocus: false);
        _moraPopupAccount = row.Id;
        _moraCompositionAnchor = anchor;
        _moraCompositionKeyboard = keyboard;
        _moraCompositionOwner = Window.GetWindow(this);
        if (_moraCompositionOwner != null)
        {
            _moraCompositionOwner.PreviewMouseMove += MoraCompositionOwner_PreviewMouseMove;
            _moraCompositionOwner.PreviewMouseDown += MoraCompositionOwner_PreviewMouseDown;
            _moraCompositionOwner.PreviewGotKeyboardFocus += MoraCompositionOwner_PreviewGotKeyboardFocus;
            _moraCompositionOwner.MouseLeave += MoraCompositionOwner_MouseLeave;
            _moraCompositionOwner.Deactivated += MoraCompositionOwner_Deactivated;
        }

        // Position the measured panel before making the overlay hit-testable.
        MoraCompositionOverlay.Visibility = Visibility.Hidden;
        DateTime day = DogfoodRecordReader.CurrentBusinessDay();
        bool readFinished = _moraQuery == null && _moraQueryDay == day && Environment.TickCount64 < _nextMoraRefresh;
        RenderMoraComposition(readFinished);
        if (_moraPopupAccount == null) return;
        PositionMoraComposition();
        if (_moraPopupAccount == null) return;
        MoraCompositionOverlay.Visibility = Visibility.Visible;
        OverviewRoot.LayoutUpdated += MoraCompositionAnchor_LayoutUpdated;
        AccountsList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(MoraCompositionLayout_ScrollChanged));
        if (_moraTotalsDay != day) _ = RefreshMoraTotalsAsync();
    }

    private void RenderMoraComposition(bool readFinished = false)
    {
        var account = GetOverviewAccounts(App.Config).FirstOrDefault(item => item.Id == _moraPopupAccount);
        if (account == null)
        {
            CloseMoraComposition(restoreFocus: false);
            return;
        }

        var day = DogfoodRecordReader.CurrentBusinessDay();
        var composition = _moraTotalsDay == day ? _moraCompositions.GetValueOrDefault(MoraAccount(account)) : null;
        _moraPopupData = composition;
        MoraCompositionSubtitle.Text = $"{account.Caption} · 业务日 {day:yyyy-MM-dd}（04:00 换日）";
        if (composition == null || (composition.Total == null && composition.Entries.Count == 0))
        {
            MoraCompositionTotal.Text = _moraTotalsDay == day ? "今日暂无本地摩拉数据"
                : readFinished ? "本地摩拉数据读取失败" : "正在读取本地摩拉数据…";
            MoraCompositionParts.ItemsSource = null;
            MoraCompositionNote.Text = "";
            MoraCompositionDetails.Visibility = Visibility.Collapsed;
            MoraCompositionEntries.ItemsSource = null;
            return;
        }

        var total = composition.Total;
        string sources = $"业务日 {composition.Entries.Count:N0} 条流水";
        MoraCompositionTotal.Text = total is { IsPartial: false }
            ? $"札记 {total.Amount:N0} 摩拉 · {sources}"
            : sources;
        var (parts, notes) = MoraCompositionPresentation.Breakdown(composition);
        MoraCompositionParts.ItemsSource = parts.Select(part =>
        {
            int index = (int)part.Kind;
            return new MoraPartRow(index, part.Label, MoraPartIcons.Value[index], MoraPartStyles[index].Tint,
                part.Summary, part.Share, part.Progress, part.TierDetails);
        }).ToArray();
        MoraCompositionNote.Text = string.Join("。", notes);
        MoraCompositionDetails.Visibility = composition.Entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (MoraCompositionDetails.IsExpanded) PopulateMoraDetails();
    }

    private void MoraCompositionDetails_Expanded(object sender, RoutedEventArgs e) => PopulateMoraDetails();

    private void PopulateMoraDetails()
    {
        MoraCompositionEntries.ItemsSource = _moraPopupData is { } composition
            ? MoraCompositionPresentation.Sources(composition) : null;
    }

    internal static (double Left, double Top, double Width, double Height) PlaceMoraComposition(
        double viewportWidth, double viewportHeight, double anchorLeft, double anchorTop,
        double anchorBottom, double desiredHeight)
    {
        const double inset = 8;
        const double gap = 5;
        double minLeft = Math.Min(inset, viewportWidth / 4);
        double minTop = Math.Min(inset, viewportHeight / 4);
        double width = Math.Min(342, viewportWidth - 2 * minLeft);
        double height = Math.Min(desiredHeight, viewportHeight - 2 * minTop);
        double maxLeft = Math.Max(minLeft, viewportWidth - minLeft - width);
        double maxTop = Math.Max(minTop, viewportHeight - minTop - height);
        double below = anchorBottom + gap;
        double above = anchorTop - gap - height;
        double top = below <= maxTop ? below : above >= minTop ? above : below;
        return (Math.Clamp(anchorLeft, minLeft, maxLeft), Math.Clamp(top, minTop, maxTop), width, height);
    }

    private void PositionMoraComposition()
    {
        if (_moraPopupAccount == null) return;
        if (!TryGetMoraAnchorBounds(out Rect anchor))
        {
            CloseMoraComposition(restoreFocus: false);
            return;
        }
        double width = OverviewRoot.ActualWidth;
        double height = OverviewRoot.ActualHeight;
        if (width <= 0 || height <= 0) return;
        _moraCompositionAnchorBounds = anchor;
        _moraCompositionViewport = new Size(width, height);
        var limits = PlaceMoraComposition(width, height, anchor.X, anchor.Top, anchor.Bottom, double.PositiveInfinity);
        MoraCompositionPanel.Width = limits.Width;
        MoraCompositionPanel.MaxHeight = limits.Height;
        MoraCompositionPanel.Measure(new Size(limits.Width, limits.Height));
        var placement = PlaceMoraComposition(width, height, anchor.X, anchor.Top, anchor.Bottom, MoraCompositionPanel.DesiredSize.Height);
        _moraCompositionPanelBounds = new Rect(placement.Left, placement.Top, placement.Width, placement.Height);
        Canvas.SetLeft(MoraCompositionPanel, placement.Left);
        Canvas.SetTop(MoraCompositionPanel, placement.Top);
    }

    private bool TryGetMoraAnchorBounds(out Rect bounds)
    {
        bounds = Rect.Empty;
        var anchor = _moraCompositionAnchor;
        if (anchor is not { IsVisible: true, DataContext: AccountRow current } || current.Id != _moraPopupAccount ||
            !anchor.IsDescendantOf(OverviewRoot))
        {
            var row = AccountsList.Items.OfType<AccountRow>().FirstOrDefault(item => item.Id == _moraPopupAccount);
            if (row == null || AccountsList.ItemContainerGenerator.ContainerFromItem(row) is not ListBoxItem container)
                return false;
            anchor = FindMoraCompositionAnchor(container);
            if (anchor is not { IsVisible: true }) return false;
            _moraCompositionAnchor = anchor;
        }

        bounds = new Rect(anchor.TranslatePoint(new Point(), OverviewRoot), anchor.RenderSize);
        var visibleList = new Rect(AccountsList.TranslatePoint(new Point(), OverviewRoot), AccountsList.RenderSize);
        return bounds.Width > 0 && bounds.Height > 0 && bounds.IntersectsWith(visibleList) &&
            bounds.IntersectsWith(new Rect(OverviewRoot.RenderSize));
    }

    private static Label? FindMoraCompositionAnchor(DependencyObject element)
    {
        if (element is Label { Name: "MoraCompositionAnchor" } anchor) return anchor;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            if (FindMoraCompositionAnchor(VisualTreeHelper.GetChild(element, i)) is { } child) return child;
        return null;
    }

    private void MoraCompositionAnchor_LayoutUpdated(object? sender, EventArgs e)
    {
        if (!TryGetMoraAnchorBounds(out Rect bounds) || bounds != _moraCompositionAnchorBounds ||
            OverviewRoot.RenderSize != _moraCompositionViewport)
            QueueMoraCompositionLayout();
    }

    private void MoraCompositionLayout_SizeChanged(object sender, SizeChangedEventArgs e) => QueueMoraCompositionLayout();

    private void MoraCompositionLayout_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange != 0 || e.HorizontalChange != 0) QueueMoraCompositionLayout();
    }

    private void QueueMoraCompositionLayout()
    {
        if (_moraPopupAccount == null || !IsMoraCompositionOpen || _moraCompositionLayout != null) return;
        _moraCompositionLayout = Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            _moraCompositionLayout = null;
            PositionMoraComposition();
        }));
    }

    private void CloseMoraComposition_Click(object sender, RoutedEventArgs e) => CloseMoraComposition(restoreFocus: true);

    internal static bool MoraCompositionContainsPointer(Rect anchor, Rect panel, Point pointer)
    {
        if (anchor.Contains(pointer) || panel.Contains(pointer)) return true;
        Rect upper = anchor.Top <= panel.Top ? anchor : panel;
        Rect lower = anchor.Top <= panel.Top ? panel : anchor;
        return pointer.Y >= upper.Bottom && pointer.Y <= lower.Top
            && pointer.X >= Math.Min(anchor.Left, panel.Left) && pointer.X <= Math.Max(anchor.Right, panel.Right);
    }

    private bool MoraCompositionContainsPointer(MouseEventArgs e)
    {
        if (_moraCompositionPanelBounds.IsEmpty || !TryGetMoraAnchorBounds(out Rect anchorBounds)) return false;
        var panelBounds = _moraCompositionPanelBounds;
        anchorBounds.Inflate(3, 3);
        panelBounds.Inflate(3, 3);
        return MoraCompositionContainsPointer(anchorBounds, panelBounds, e.GetPosition(OverviewRoot));
    }

    private void MoraCompositionOwner_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_moraCompositionKeyboard && !MoraCompositionContainsPointer(e))
            CloseMoraComposition(restoreFocus: false);
    }

    private void MoraCompositionOwner_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!MoraCompositionContainsPointer(e))
            CloseMoraComposition(restoreFocus: false);
    }

    private void MoraCompositionOwner_PreviewGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_moraCompositionKeyboard || ReferenceEquals(e.NewFocus, _moraCompositionAnchor)) return;
        if (e.NewFocus is not Visual visual || !visual.IsDescendantOf(MoraCompositionPanel))
            CloseMoraComposition(restoreFocus: false);
    }

    private void MoraCompositionOwner_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_moraCompositionKeyboard) CloseMoraComposition(restoreFocus: false);
    }

    private void MoraCompositionOwner_Deactivated(object? sender, EventArgs e)
        => CloseMoraComposition(restoreFocus: false);

    private void MoraComposition_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseMoraComposition(restoreFocus: true);
    }

    private void CloseMoraComposition(bool restoreFocus)
    {
        if (_moraPopupAccount == null) return;
        var anchor = _moraCompositionAnchor;
        bool keyboard = _moraCompositionKeyboard;
        OverviewRoot.LayoutUpdated -= MoraCompositionAnchor_LayoutUpdated;
        AccountsList.RemoveHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(MoraCompositionLayout_ScrollChanged));
        if (_moraCompositionOwner != null)
        {
            _moraCompositionOwner.PreviewMouseMove -= MoraCompositionOwner_PreviewMouseMove;
            _moraCompositionOwner.PreviewMouseDown -= MoraCompositionOwner_PreviewMouseDown;
            _moraCompositionOwner.PreviewGotKeyboardFocus -= MoraCompositionOwner_PreviewGotKeyboardFocus;
            _moraCompositionOwner.MouseLeave -= MoraCompositionOwner_MouseLeave;
            _moraCompositionOwner.Deactivated -= MoraCompositionOwner_Deactivated;
            _moraCompositionOwner = null;
        }
        _moraCompositionAnchor = null;
        _moraCompositionAnchorBounds = Rect.Empty;
        _moraCompositionPanelBounds = Rect.Empty;
        _moraCompositionViewport = default;
        _moraCompositionKeyboard = false;
        _moraCompositionLayout?.Abort();
        _moraCompositionLayout = null;
        MoraCompositionOverlay.Visibility = Visibility.Collapsed;
        _moraPopupAccount = null;
        _moraPopupData = null;
        MoraCompositionDetails.IsExpanded = false;
        MoraCompositionParts.ItemsSource = null;
        MoraCompositionEntries.ItemsSource = null;
        MoraCompositionScroll.ScrollToTop();
        if (restoreFocus && keyboard && anchor is { IsVisible: true })
        {
            _restoringMoraCompositionFocus = true;
            try { anchor.Focus(); }
            finally { _restoringMoraCompositionFocus = false; }
        }
    }
}
