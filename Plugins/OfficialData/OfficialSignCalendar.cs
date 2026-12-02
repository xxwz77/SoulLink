using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace SoulLink.Plugins.OfficialData;

internal sealed record OfficialSignReward(string Name, string Icon, int? Count);
internal sealed record OfficialSignDay(DateOnly Date, bool Signed, bool Today, OfficialSignReward? Reward);

internal sealed record OfficialSignMonth(DateOnly Month, DateOnly Today, bool? SignedToday, int? SignedDays,
    IReadOnlySet<DateOnly> SignedDates, IReadOnlyList<OfficialSignReward> Rewards)
{
    internal static OfficialSignMonth From(object reply)
    {
        var root = JsonSerializer.SerializeToElement(reply);
        var month = ParseDate(Text(root, "month") + "-01");
        var today = ParseDate(Text(root, "today"));
        if (month == default || today.Year != month.Year || today.Month != month.Month)
            throw new InvalidDataException("官方签到日历缺少有效月份。");
        bool? signedToday = root.TryGetProperty("isSignedToday", out var signed) && signed.ValueKind is
            JsonValueKind.True or JsonValueKind.False ? signed.GetBoolean() : null;
        var signedDays = Number(root, "signedDays");
        var dates = root.GetProperty("signedDates").EnumerateArray().Select(date => ParseDate(date.GetString()))
            .Where(date => date.Year == month.Year && date.Month == month.Month).ToHashSet();
        if (signedToday == true) dates.Add(today);
        var rewards = root.GetProperty("rewards").EnumerateArray().Select(item =>
            new OfficialSignReward(Text(item, "name"), Text(item, "icon"), Number(item, "count"))).ToArray();
        return new(month, today, signedToday, signedDays, dates, rewards);
    }

    internal IEnumerable<OfficialSignDay> Days()
    {
        for (int day = 1; day <= DateTime.DaysInMonth(Month.Year, Month.Month); day++)
        {
            var date = Month.AddDays(day - 1);
            bool signed = SignedDates.Contains(date);
            // Official rewards are indexed by sign-in count, not the day of the month.
            int index = SignedDays is int count && SignedToday is bool done && date >= Today
                ? count - (done ? 1 : 0) + day - Today.Day : -1;
            var reward = index >= 0 && index < Rewards.Count ? Rewards[index] : null;
            yield return new(date, signed, date == Today, reward);
        }
    }

    private static DateOnly ParseDate(string? value) => DateOnly.TryParseExact(value, "yyyy-MM-dd",
        CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : default;
    private static string Text(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    private static int? Number(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int result)
            ? result : null;
}

internal sealed class OfficialSignCalendar : StackPanel
{
    private static readonly string[] Weekdays = ["周一", "周二", "周三", "周四", "周五", "周六", "周日"];
    private readonly OfficialRewardImages _images = new();
    private sealed record RewardImage(Image Target, TextBlock Placeholder);

    internal void ShowStatus(string message)
    {
        Children.Clear();
        if (message.Length > 0) Children.Add(OfficialIncomeHistory.Label(message, "TextSecondary"));
    }

    internal void SetMonth(OfficialSignMonth model, CancellationToken ct)
    {
        Children.Clear();
        string today = model.SignedToday switch { true => "今日已签到", false => "今日未签到", _ => "今日签到状态未知" };
        string total = model.SignedDays is int days ? $" · 本月累计 {days} 天" : "";
        var title = OfficialIncomeHistory.Label($"{model.Month.Year} 年 {model.Month.Month} 月 · {today}{total}", "TextPrimary");
        title.FontWeight = FontWeights.SemiBold;
        Children.Add(title);

        var grid = new Grid { Margin = new Thickness(0, 2, 0, 4) };
        int offset = ((int)model.Month.DayOfWeek + 6) % 7;
        int rows = (offset + DateTime.DaysInMonth(model.Month.Year, model.Month.Month) + 6) / 7;
        for (int i = 0; i < 7; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i <= rows; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int column = 0; column < 7; column++)
        {
            var heading = OfficialIncomeHistory.Label(Weekdays[column], "TextSecondary");
            heading.HorizontalAlignment = HorizontalAlignment.Center;
            AddAt(grid, heading, row: 0, column);
        }
        var images = new Dictionary<Uri, List<RewardImage>>();
        foreach (var day in model.Days())
        {
            int index = offset + day.Date.Day - 1;
            AddAt(grid, Cell(day, images), index / 7 + 1, index % 7);
        }
        Children.Add(grid);
        Children.Add(OfficialIncomeHistory.Label("✓ 已签到　·　后续奖励按连续签到预计", "TextSecondary"));
        foreach (var (uri, targets) in images)
            _ = AssignImagesAsync(uri, targets, ct);
    }

    private static StackPanel Cell(OfficialSignDay day, Dictionary<Uri, List<RewardImage>> images)
    {
        var cell = new StackPanel { Margin = new Thickness(3, 2, 3, 2) };
        var tile = new Border { Height = 50, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1) };
        tile.SetResourceReference(Border.BorderBrushProperty, day.Today ? "DesktopAccent" : "StrokeSoft");
        tile.SetResourceReference(Border.BackgroundProperty, day.Signed || day.Today ? "DesktopSelection" : "DesktopRow");
        cell.Children.Add(tile);
        var contents = new Grid();
        tile.Child = contents;
        if (day.Reward is { } reward)
        {
            var item = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var icon = new Grid { Width = 24, Height = 24 };
            var placeholder = OfficialIncomeHistory.Label("礼", "TextSecondary", new Thickness(0));
            placeholder.HorizontalAlignment = HorizontalAlignment.Center;
            placeholder.VerticalAlignment = VerticalAlignment.Center;
            var image = new Image { Stretch = System.Windows.Media.Stretch.Uniform };
            icon.Children.Add(placeholder);
            icon.Children.Add(image);
            item.Children.Add(icon);
            if (reward.Count is int amount)
            {
                var amountLabel = OfficialIncomeHistory.Label($"×{amount}", "TextSecondary", new Thickness(0));
                amountLabel.FontSize = 11;
                amountLabel.HorizontalAlignment = HorizontalAlignment.Center;
                item.Children.Add(amountLabel);
            }
            contents.Children.Add(item);
            if (OfficialRewardImages.Resolve(reward.Icon) is Uri uri)
            {
                if (!images.TryGetValue(uri, out var replacements)) images[uri] = replacements = [];
                replacements.Add(new(image, placeholder));
            }
        }
        if (day.Signed)
        {
            var marker = OfficialIncomeHistory.Label("✓", "DesktopAccent", new Thickness(2, 0, 4, 0));
            marker.HorizontalAlignment = HorizontalAlignment.Right;
            marker.VerticalAlignment = VerticalAlignment.Top;
            contents.Children.Add(marker);
        }
        var caption = OfficialIncomeHistory.Label(day.Today ? $"今 {day.Date.Day}" : day.Date.Day.ToString(),
            day.Today ? "DesktopAccent" : "TextPrimary", new Thickness(0, 2, 0, 1));
        caption.HorizontalAlignment = HorizontalAlignment.Center;
        if (day.Today) caption.FontWeight = FontWeights.SemiBold;
        cell.Children.Add(caption);
        string details = day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) +
            (day.Signed ? " · 已签到" : "") + (day.Reward is { } shown
                ? $" · {(day.Signed ? "" : "预计")}{shown.Name}{(shown.Count is int count ? $" ×{count}" : "")}" : "");
        cell.ToolTip = details;
        AutomationProperties.SetName(cell, details);
        return cell;
    }

    private async Task AssignImagesAsync(Uri uri, List<RewardImage> targets, CancellationToken ct)
    {
        var bitmap = await _images.LoadAsync(uri, ct);
        if (bitmap == null || ct.IsCancellationRequested) return;
        foreach (var (target, placeholder) in targets)
        {
            target.Source = bitmap;
            placeholder.Visibility = Visibility.Collapsed;
        }
    }

    private static void AddAt(Grid grid, FrameworkElement element, int row, int column)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }
}

internal sealed class OfficialRewardImages
{
    private const int MaxImageBytes = 1024 * 1024;
    private static readonly string[] HostSuffixes = ["mihoyo.com", "hoyoverse.com", "miyoushe.com", "hoyolab.com"];
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    { Timeout = TimeSpan.FromSeconds(8) };
    private readonly Dictionary<Uri, BitmapSource> _cache = new();
    private readonly SemaphoreSlim _downloads = new(4);

    internal static Uri? Resolve(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.Port == 443 && uri.UserInfo.Length == 0 && HostSuffixes.Any(suffix =>
            uri.IdnHost.Equals(suffix, StringComparison.OrdinalIgnoreCase) ||
            uri.IdnHost.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase)) ? uri : null;

    internal async Task<BitmapSource?> LoadAsync(Uri uri, CancellationToken ct)
    {
        try
        {
            if (_cache.TryGetValue(uri, out var cached)) return cached;
            await _downloads.WaitAsync(ct);
            try
            {
                if (_cache.TryGetValue(uri, out cached)) return cached;
                var image = await Task.Run(() => FetchAsync(uri, ct), ct);
                if (image == null) return null;
                if (_cache.Count >= 64) _cache.Remove(_cache.Keys.First());
                _cache[uri] = image;
                return image;
            }
            finally { _downloads.Release(); }
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException
            or FormatException or NotSupportedException or InvalidOperationException or System.Runtime.InteropServices.ExternalException)
        {
            return null;
        }
    }

    private static async Task<BitmapSource?> FetchAsync(Uri uri, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        using var response = await Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxImageBytes) return null;
        using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] bytes = new byte[8192];
        int count;
        while ((count = await body.ReadAsync(bytes, token).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + count > MaxImageBytes) return null;
            buffer.Write(bytes, 0, count);
        }
        buffer.Position = 0;
        var decoder = BitmapDecoder.Create(buffer, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var frame = decoder.Frames.FirstOrDefault();
        if (frame == null || frame.PixelWidth is < 1 or > 8192 || frame.PixelHeight is < 1 or > 8192) return null;
        buffer.Position = 0;
        var image = new BitmapImage();
        image.BeginInit();
        image.StreamSource = buffer;
        image.CacheOption = BitmapCacheOption.OnLoad;
        if (frame.PixelWidth >= frame.PixelHeight) image.DecodePixelWidth = Math.Min(64, frame.PixelWidth);
        else image.DecodePixelHeight = Math.Min(64, frame.PixelHeight);
        image.EndInit();
        image.Freeze();
        return image;
    }
}
