using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SoulLink.Services;

namespace SoulLink.Plugins.QqBot;

internal static class QqOverviewCard
{
    internal const int GroupsPerPage = 12;
    private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");

    internal static Task<byte[]> RenderAsync(MessagingOverview data, bool showGroups, int page, CancellationToken ct) =>
        Application.Current.Dispatcher.InvokeAsync(() => Render(data, showGroups, page),
            System.Windows.Threading.DispatcherPriority.Background, ct).Task;

    internal static byte[] Render(MessagingOverview data, bool showGroups, int page)
    {
        var groups = data.Groups.OrderByDescending(group => group.Name == data.Group)
            .ThenByDescending(group => group.StartedAt).ThenBy(group => group.Name, StringComparer.CurrentCulture)
            .Skip((page - 1) * GroupsPerPage).Take(GroupsPerPage).ToArray();
        int groupRows = (groups.Length + 1) / 2;
        int height = showGroups ? 418 + Math.Max(groupRows, 1) * 112 : 838;
        var visual = new DrawingVisual();
        using (var pen = visual.RenderOpen())
        {
            void Box(int x, int y, int width, int h, string color, int radius = 15) =>
                pen.DrawRoundedRectangle(Brush(color), null, new Rect(x, y, width, h), radius, radius);
            void Text(string value, int x, int y, int size, string color = "#f1f3ff", bool bold = false, int width = 640)
            {
                var type = new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal,
                    bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
                var text = new FormattedText(value, Chinese, FlowDirection.LeftToRight, type, size, Brush(color), 1)
                { MaxTextWidth = width, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
                pen.DrawText(text, new Point(x, y));
            }
            void Metric(string label, string value, int x, int y)
            {
                Box(x, y, 307, 88, "#222d44");
                Text(label, x + 16, y + 9, 19, "#aab7d4");
                Text(string.IsNullOrWhiteSpace(value) ? "—" : value, x + 16, y + 36, 25, bold: true, width: 278);
            }

            Box(0, 0, 720, height, "#101628", 0);
            Box(18, 18, 684, height - 36, "#171f34", 26);
            Box(44, 44, 30, 5, "#c9beff", 3);
            Text(showGroups ? "配置组状态" : "运行概况", 44, 60, 25, "#aab7d4", true);
            Text(data.Name, 44, 98, 40, bold: true, width: 628);
            if (showGroups)
            {
                var active = data.Groups.FirstOrDefault(group => group.Name == data.Group && group.Status == "运行中");
                Text("当前运行", 44, 166, 24, bold: true);
                Box(44, 209, 632, 90, "#272945");
                string current = data.Group.Length > 0 ? data.Group : data.GroupsAvailable ? "暂无运行中的配置组" : "暂无配置组数据";
                Text(current, 61, 218, 28, bold: true, width: 590);
                if (active?.StartedAt > DateTime.MinValue)
                {
                    var elapsed = Math.Max(0, (DateTime.Now - active.StartedAt).TotalMinutes);
                    Text($"{active.StartedAt:HH:mm} 开始 · 已运行 {(int)elapsed} 分钟", 61, 260, 18, "#aab7d4");
                }
                Text("配置组记录", 44, 311, 24, bold: true);
                if (groups.Length == 0) Text("今日暂无配置组记录", 44, 366, 22, "#aab7d4");
                for (int index = 0; index < groups.Length; index++)
                {
                    var group = groups[index];
                    int x = 44 + (index % 2) * 325, y = 350 + (index / 2) * 112;
                    Box(x, y, 307, 100, "#1e293f");
                    Text(group.Name, x + 16, y + 10, 24, bold: true, width: 276);
                    var time = group.EndedAt > DateTime.MinValue ? $"{group.EndedAt:HH:mm} 结束" :
                        group.StartedAt > DateTime.MinValue ? $"{group.StartedAt:HH:mm} 开始" : "";
                    string status = time.Length == 0 ? group.Status : $"{group.Status} · {time}";
                    string tint = group.Status switch
                    {
                        "已完成" => "#9ee8cf", "运行中" => "#c9beff", "失败" or "已中断" or "已取消" => "#ffc4cb", _ => "#aab7d4"
                    };
                    Text(status, x + 16, y + 50, 18, tint, width: 276);
                }
                int pages = (data.Groups.Length + GroupsPerPage - 1) / GroupsPerPage;
                if (pages > 1)
                    Text($"第 {page} / {pages} 页", 515, 311, 18, "#aab7d4", width: 160);
            }
            else
            {
                Box(44, 168, 632, 42, "#222d44");
                Text((data.Online ? "会话在线" : "会话离线") + "   ·   " +
                    (data.BgiRunning ? "BetterGI 运行中" : "BetterGI 未运行"), 58, 176, 21, "#c9beff", true);
                Text("当前运行", 44, 236, 25, bold: true);
                Metric("配置组", data.Group, 44, 281);
                Metric("当前任务", data.Task, 369, 281);
                Metric("路线进度", data.Route, 44, 381);
                Metric("任务累计运行", data.Elapsed, 369, 381);
                Text("今日数据", 44, 500, 25, bold: true);
                Metric("今日 A/B 线", data.DogfoodRoute, 44, 545);
                Metric("狗粮经验 / 摩拉", data.DogfoodExp == null && data.DogfoodMora == null
                    ? "—" : $"{Number(data.DogfoodExp)} / {Number(data.DogfoodMora)}", 369, 545);
                Metric("今日原石", Number(data.Primogems), 44, 645);
                Metric("今日摩拉总收益", Number(data.MoraIncome) + (data.MoraIncome != null && data.MoraPartial ? "（部分）" : ""), 369, 645);
            }
            Text("SoulLink", 44, height - 52, 17, "#aab7d4");
            Text(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture), 577, height - 52, 17, "#aab7d4");
        }
        var bitmap = new RenderTargetBitmap(720, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var jpeg = new JpegBitmapEncoder { QualityLevel = 91 };
        jpeg.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new MemoryStream();
        jpeg.Save(output);
        return output.ToArray();
    }

    private static string Number(long? value) => value?.ToString("N0", Chinese) ?? "—";
    private static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));
}
