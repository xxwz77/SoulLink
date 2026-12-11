using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace SoulLink.Views;

internal sealed partial class CoopWaitRoomControl
{
    private readonly List<Action> _refreshBoards = [];
    private readonly HashSet<Task> _boardReads = [];
    private sealed record BoardEntry(string Account, long Value, string? Detail = null);

    private static string BoardTitle(string board) => board switch { "bomb" => "炸弹榜", "mama" => "妈妈榜", _ => "收益榜" };
    private static string PeriodTitle(CoopLeaderboardPeriod period) => period switch
    {
        CoopLeaderboardPeriod.Daily => "日榜", CoopLeaderboardPeriod.Monthly => "月榜", _ => "总榜"
    };

    private static string BoardRemark(string board, int rank) => (board, rank) switch
    {
        ("bomb", 1) => "烟花总导演，车队为你预留了灭火器。",
        ("bomb", 2) => "导火索都认得你了。",
        ("bomb", 3) => "下趟记得剪对线。",
        ("mama", 1) => "半个车队都是你带大的。",
        ("mama", 2) => "副驾常备三份便当。",
        ("mama", 3) => "总给队友留个座。",
        ("gain", 1) => "背包郑重申请扩容。",
        ("gain", 2) => "背包拉链开始加班。",
        ("gain", 3) => "又攒下一轮强化材料。",
        _ => ""
    };

    private static void ShowBoardRows(StackPanel panel, string board, IEnumerable<BoardEntry> entries)
    {
        panel.Children.Clear();
        long? previous = null;
        int index = 0, rank = 0;
        foreach (var entry in entries.OrderByDescending(row => row.Value).ThenBy(row => row.Account, StringComparer.Ordinal))
        {
            index++;
            if (entry.Value != previous) rank = index;
            previous = entry.Value;
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            var number = Text(rank.ToString("00"), rank <= 3 ? "DesktopAccent" : "TextSecondary");
            number.FontWeight = FontWeights.Bold;
            number.MinWidth = 32;
            number.Margin = new(0, 3, 10, 0);
            grid.Children.Add(number);
            var body = new StackPanel();
            Grid.SetColumn(body, 1);
            grid.Children.Add(body);
            var line = new WrapPanel();
            body.Children.Add(line);
            var name = Text(entry.Account, "TextPrimary");
            name.FontWeight = FontWeights.SemiBold;
            name.Margin = new(0, 3, 14, 3);
            name.MaxWidth = 220;
            line.Children.Add(name);
            string unit = board switch { "gain" => "经验", "bomb" => "次", _ => "分" };
            line.Children.Add(Text($"{entry.Value:N0} {unit}", "DesktopAccent"));
            if (entry.Detail != null) body.Children.Add(Text(entry.Detail, "TextSecondary"));
            string remark = BoardRemark(board, rank);
            if (remark.Length > 0) body.Children.Add(Text(remark, "TextSecondary"));
            var card = Card(grid, new(0, 0, 0, 7));
            card.Padding = new(12, 6, 12, 6);
            panel.Children.Add(card);
        }
    }

    private static BoardEntry GainEntry(CoopGainScore gain) => new(gain.Account, gain.TotalExp,
        $"单机　{gain.SoloExp:N0} 经验 · {gain.SoloMora:N0} 摩拉　　联机　{gain.CoopExp:N0} 经验 · {gain.CoopMora:N0} 摩拉");

    private static BoardEntry[] DemoEntries(string board, CoopLeaderboardPeriod period)
    {
        int k = period switch { CoopLeaderboardPeriod.Daily => 1, CoopLeaderboardPeriod.Monthly => 9, _ => 32 };
        return board switch
        {
            "bomb" => [new("纸飞机", 5*k), new("半糖汽水", 3*k), new("晚风", 2*k), new("提瓦特流动维修小队", k)],
            "mama" => [new("栗子粥", 12*k), new("青团", 8*k), new("云吞", 5*k), new("松子", 5*k)],
            _ => [GainEntry(new("小满仓", 21000*k, 16000*k, 27600*k, 21200*k)),
                  GainEntry(new("杏仁茶", 19200*k, 13800*k, 17000*k, 12000*k)),
                  GainEntry(new("星落", 14800*k, 11200*k, 15000*k, 11000*k)),
                  GainEntry(new("今天也在捡圣遗物的小企鹅", 10800*k, 9400*k, 7200*k, 5500*k))]
        };
    }

    internal static FrameworkElement BuildLeaderboardPreview(string board, CoopLeaderboardPeriod period)
    {
        var rows = new StackPanel();
        ShowBoardRows(rows, board, DemoEntries(board, period));
        return Section(BoardTitle(board) + " · " + PeriodTitle(period), Text("模拟数据", "DesktopAccent"), rows);
    }

    private FrameworkElement BuildRideLeaderboards(string board)
    {
        var filters = new WrapPanel { Margin = new(0, 0, 0, 6) };
        var periods = Enum.GetValues<CoopLeaderboardPeriod>();
        var period = new ComboBox { ItemsSource = periods.Select(PeriodTitle).ToArray(), SelectedIndex = 0, MinWidth = 94 };
        period.ToolTip = "按北京时间统计：日榜从当天零点开始，月榜从当月一日开始。";
        System.Windows.Automation.AutomationProperties.SetName(period, "统计周期");
        var demo = new CheckBox { Content = "模拟预览", VerticalAlignment = VerticalAlignment.Center };
        var refresh = new Button { Content = "刷新" };
        refresh.SetResourceReference(StyleProperty, "GhostButton");
        foreach (Control item in new Control[] {period, refresh, demo})
        {
            item.Margin = new(0, 2, 12, 5);
            filters.Children.Add(item);
        }
        var status = Text("", "TextSecondary");
        var rows = new StackPanel();
        var panel = Section(BoardTitle(board), filters, status, rows);
        CancellationTokenSource? pending = null;
        async Task LoadAsync()
        {
            pending?.Cancel();
            if (!panel.IsVisible || period.SelectedIndex < 0) return;
            var selected = periods[period.SelectedIndex];
            rows.Children.Clear();
            if (demo.IsChecked == true)
            {
                status.Text = "模拟数据";
                ShowBoardRows(rows, board, DemoEntries(board, selected));
                return;
            }
            if (_activity is not { } activity || _getAccess() is not CoopPresenceAccess access) return;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(activity.Token);
            pending = request;
            status.Text = "正在读取…";
            try
            {
                var result = await access.ReadScoreTablesAsync(selected, request.Token);
                if (request.IsCancellationRequested) return;
                var entries = board == "gain" ? result.Gain.Select(GainEntry)
                    : (board == "bomb" ? result.Bomb : result.Mama).Select(s => new BoardEntry(s.Account, s.Score));
                ShowBoardRows(rows, board, entries);
                status.Text = rows.Children.Count == 0 ? "本期暂无记录。" : board == "gain" ? "按狗粮总经验排名" : "";
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (System.Net.Http.HttpRequestException e) when (!request.IsCancellationRequested &&
                e.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                status.Text = e.StatusCode == System.Net.HttpStatusCode.Forbidden
                    ? "当前账号未获联机狗粮授权。" : "请登录 SoulLink 远程账号。";
            }
            catch (Exception) { if (!request.IsCancellationRequested) status.Text = "读取失败，请刷新重试。"; }
            finally { if (ReferenceEquals(pending, request)) pending = null; }
        }
        async void Refresh()
        {
            var task = LoadAsync();
            _boardReads.Add(task);
            try { await task; } finally { _boardReads.Remove(task); }
        }
        _refreshBoards.Add(() => { if (panel.IsVisible && pending == null) Refresh(); });
        panel.IsVisibleChanged += (_, _) => Refresh();
        period.SelectionChanged += (_, _) => Refresh();
        demo.Checked += (_, _) => Refresh();
        demo.Unchecked += (_, _) => Refresh();
        refresh.Click += (_, _) => Refresh();
        return panel;
    }
}
