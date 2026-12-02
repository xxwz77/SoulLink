using System.Text.Json;

namespace SoulLink.Plugins.Notifications;

internal sealed record ChannelField(string Key, string Label, bool Secret = false, string Default = "", bool Required = true);

internal sealed class ChannelContext(IReadOnlyDictionary<string, string> values, HttpClient http,
    DateTimeOffset timestamp, string account = "", byte[]? image = null, bool isFlowNotification = false)
{
    public string Get(string key) => values.TryGetValue(key, out var value) ? value : "";
    public HttpClient Http { get; } = http;
    public DateTimeOffset Timestamp { get; } = timestamp;
    public string Account { get; } = account;
    public byte[]? Image { get; } = image;
    public bool IsFlowNotification { get; } = isFlowNotification;
    public bool HasBody(string body) => IsFlowNotification ? body.Length != 0 : !string.IsNullOrWhiteSpace(body);
    public static bool IsPng(byte[] bytes) => bytes is [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, ..];
    public static bool IsJpeg(byte[] bytes) => bytes is [0xff, 0xd8, 0xff, ..];
    public static string ScreenshotFileName(byte[] bytes) => IsJpeg(bytes) ? "screenshot.jpg" : "screenshot.png";
    public static string ScreenshotMediaType(byte[] bytes) => IsJpeg(bytes) ? "image/jpeg" : "image/png";

    public static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(1024 * 1024, ct).ConfigureAwait(false);
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
        return document.RootElement.Clone();
    }
}
