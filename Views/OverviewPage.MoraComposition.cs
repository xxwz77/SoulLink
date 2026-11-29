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
    private sealed record MoraPartRow(string Label, ImageSource Icon, string Tint, string Summary, string Share,
        double Progress, string EliteTiers);
    private sealed record MoraEntryRow(string Time, string Source, string Amount);

    private static readonly (string Label, string Icon, string Tint, Int32Rect Bounds)[] MoraPartStyles =
    [
        ("精英怪", "ruin_guard", "#D9A43A", Int32Rect.Empty),
        ("小怪", "hilichurl", "#9B7BD8", Int32Rect.Empty),
        ("宝箱", "luxurious_chest", "#E8A23D", new(20, 18, 225, 230)),
        ("罐子收益", "ceramic_jar", "#C47A50", new(60, 29, 140, 215)),
        ("日常奖励", "commission", "#5F9A83", Int32Rect.Empty),
        ("狗粮收益", "sanctifying_elixir", "#AD825A", new(49, 15, 163, 230)),
        ("体力收益", "fragile_resin", "#6185BA", new(33, 32, 198, 195)),
        ("其他收益", "mora", "#6C8EBF", Int32Rect.Empty)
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
    private Button? _moraCompositionAnchor;
    private Window? _moraCompositionOwner;
    private DispatcherOperation? _moraCompositionLayout;
    private bool _moraCompositionKeyboard;
    private bool IsMoraCompositionOpen => MoraCompositionOverlay.Visibility == Visibility.Visible;

    private void MoraCompositionAnchor_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is Button button) OpenMoraComposition(button, keyboard: false);
    }

    private void MoraCompositionAnchor_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not Button button || e.Key is not (Key.Enter or Key.Space)) return;
        e.Handled = true;
        OpenMoraComposition(button, keyboard: true);
    }

    private void OpenMoraComposition_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { IsMouseOver: false } button) OpenMoraComposition(button, keyboard: true);
    }

    private void OpenMoraComposition(Button button, bool keyboard)
    {
        if (button.DataContext is not AccountRow row) return;
        if (_moraCompositionAnchor != button)
        {
            CloseMoraComposition(restoreFocus: false);
            _moraPopupAccount = row.Id;
            _moraCompositionAnchor = button;
            _moraCompositionKeyboard = keyboard;
            _moraCompositionOwner = Window.GetWindow(this);
            if (_moraCompositionOwner != null)
            {
                _moraCompositionOwner.PreviewMouseMove += MoraCompositionOwner_PreviewMouseMove;
                _moraCompositionOwner.PreviewMouseDown += MoraCompositionOwner_PreviewMouseDown;
                _moraCompositionOwner.MouseLeave += MoraCompositionOwner_MouseLeave;
                _moraCompositionOwner.Deactivated += MoraCompositionOwner_Deactivated;
            }
            // Position the measured panel before making the overlay hit-testable.
            MoraCompositionOverlay.Visibility = Visibility.Hidden;
            RenderMoraComposition();
            if (_moraCompositionAnchor != button) return;
            PositionMoraComposition();
            MoraCompositionOverlay.Visibility = Visibility.Visible;
            if (_moraTotalsDay != DogfoodRecordReader.CurrentBusinessDay()) _ = RefreshMoraTotalsAsync();
        }
        if (!keyboard) return;
        _moraCompositionKeyboard = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_moraCompositionAnchor == button && _moraCompositionKeyboard) CloseMoraCompositionButton.Focus();
        }));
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
        decimal gap = total is { IsPartial: false } ? (decimal)total.Amount - composition.RecordedAmount : 0;
        MoraCompositionTotal.Text = total == null
            ? $"{composition.Entries.Count:N0} 条来源记录"
            : $"{total.Amount:N0} 摩拉{(total.IsPartial ? "（部分）" : "")} · {composition.Entries.Count:N0} 条来源记录";
        string eliteTiers = string.Join("  ", composition.EliteTiers.Select(tier => $"{tier.Value}×{tier.RecordCount}"));
        MoraCompositionParts.ItemsSource = composition.Parts
            .Where(part => part.Kind != DailyMoraLedger.IncomeKind.Unknown)
            .OrderBy(part => part.Kind switch
            {
                DailyMoraLedger.IncomeKind.Jar => DailyMoraLedger.IncomeKind.Chest,
                DailyMoraLedger.IncomeKind.Chest => DailyMoraLedger.IncomeKind.Jar,
                _ => part.Kind
            })
            .Select(part => FormatMoraPart(part, total?.Amount ?? 0,
                part.Kind == DailyMoraLedger.IncomeKind.Other ? Math.Max(0, gap) : 0,
                part.Kind == DailyMoraLedger.IncomeKind.Elite ? eliteTiers : "")).ToArray();

        var notes = new List<string>();
        var unknown = composition.Parts.Single(part => part.Kind == DailyMoraLedger.IncomeKind.Unknown);
        if (unknown.RecordCount > 0) notes.Add($"未分类 {unknown.Amount:N0} 摩拉 · {unknown.RecordCount:N0} 条");
        if (composition.MissingAmountCount > 0) notes.Add($"{composition.MissingAmountCount:N0} 条流水缺少金额");
        if (gap > 0) notes.Add($"其他收益含札记汇总差额 {gap:N0} 摩拉，暂无对应流水明细");
        if (gap < 0) notes.Add($"本地流水比札记汇总多 {-gap:N0} 摩拉");
        MoraCompositionNote.Text = string.Join("。", notes);
        MoraCompositionDetails.Visibility = composition.Entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (MoraCompositionDetails.IsExpanded) PopulateMoraDetails();
    }

    private static MoraPartRow FormatMoraPart(DailyMoraLedger.IncomePart part, long total, decimal extraAmount, string eliteTiers)
    {
        int index = (int)part.Kind;
        var (label, _, tint, _) = MoraPartStyles[index];
        decimal amount = part.Amount + extraAmount;
        double share = total > 0 ? 100.0 * (double)amount / total : 0;
        string count = part.MonsterDailyLimit is int limit
            ? $"{part.MonsterCount:N0} 只" + (part.MonsterCountInvalid ? $"（数据错误，日上限 {limit:N0} 只）" : "")
            : $"{part.RecordCount:N0} 条";
        return new(label, MoraPartIcons.Value[index], tint,
            $"{amount:N0} 摩拉 · {count}",
            total > 0 ? $"{share:N2}%" : "—", Math.Clamp(share, 0, 100), eliteTiers);
    }

    private void MoraCompositionDetails_Expanded(object sender, RoutedEventArgs e) => PopulateMoraDetails();

    private void PopulateMoraDetails()
    {
        MoraCompositionEntries.ItemsSource = _moraPopupData?.Entries.Select(entry => new MoraEntryRow(
            DateTimeOffset.FromUnixTimeMilliseconds(entry.TimeMs).LocalDateTime.ToString("MM-dd HH:mm"),
            entry.Kind switch
            {
                DailyMoraLedger.IncomeKind.DailyReward => $"日常奖励 · {entry.Action}",
                DailyMoraLedger.IncomeKind.Dogfood => $"狗粮收益 · {entry.Action}",
                DailyMoraLedger.IncomeKind.ResinReward => $"体力收益 · {entry.Action}",
                DailyMoraLedger.IncomeKind.Jar when entry.RouteName != null => $"罐子收益 · {entry.RouteName}",
                _ => entry.Action.Length == 0 ? "来源缺失" : entry.Action
            },
            entry.Amount is long amount ? $"{amount:N0} 摩拉" : "金额缺失")).ToArray();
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
        if (_moraCompositionAnchor is not { } anchor) return;
        if (!anchor.IsDescendantOf(OverviewRoot))
        {
            CloseMoraComposition(restoreFocus: false);
            return;
        }
        double width = OverviewRoot.ActualWidth;
        double height = OverviewRoot.ActualHeight;
        if (width <= 0 || height <= 0) return;
        var anchorTop = anchor.TranslatePoint(new Point(), OverviewRoot);
        var anchorBottom = anchor.TranslatePoint(new Point(0, anchor.ActualHeight), OverviewRoot);
        var limits = PlaceMoraComposition(width, height, anchorTop.X, anchorTop.Y, anchorBottom.Y, double.PositiveInfinity);
        MoraCompositionPanel.Width = limits.Width;
        MoraCompositionPanel.MaxHeight = limits.Height;
        MoraCompositionPanel.Measure(new Size(limits.Width, limits.Height));
        var placement = PlaceMoraComposition(width, height, anchorTop.X, anchorTop.Y,
            anchorBottom.Y, MoraCompositionPanel.DesiredSize.Height);
        Canvas.SetLeft(MoraCompositionPanel, placement.Left);
        Canvas.SetTop(MoraCompositionPanel, placement.Top);
    }

    private void MoraCompositionLayout_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_moraCompositionAnchor == null || !IsMoraCompositionOpen || _moraCompositionLayout != null) return;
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
        if (_moraCompositionAnchor is not { IsVisible: true } anchor || !anchor.IsDescendantOf(OverviewRoot)) return false;
        var anchorBounds = new Rect(anchor.TranslatePoint(new Point(), OverviewRoot), anchor.RenderSize);
        var panelBounds = new Rect(new Point(Canvas.GetLeft(MoraCompositionPanel), Canvas.GetTop(MoraCompositionPanel)),
            MoraCompositionPanel.RenderSize);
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
        var anchor = _moraCompositionAnchor;
        if (anchor == null) return;
        if (_moraCompositionOwner != null)
        {
            _moraCompositionOwner.PreviewMouseMove -= MoraCompositionOwner_PreviewMouseMove;
            _moraCompositionOwner.PreviewMouseDown -= MoraCompositionOwner_PreviewMouseDown;
            _moraCompositionOwner.MouseLeave -= MoraCompositionOwner_MouseLeave;
            _moraCompositionOwner.Deactivated -= MoraCompositionOwner_Deactivated;
            _moraCompositionOwner = null;
        }
        _moraCompositionAnchor = null;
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
        if (restoreFocus && anchor.IsVisible) anchor.Focus();
    }
}
