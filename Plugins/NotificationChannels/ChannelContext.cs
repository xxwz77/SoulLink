using System.Text.Json;

namespace SoulLink.Plugins.Notifications;

internal sealed record ChannelField(string Key, string Label, bool Secret = false, string Default = "", bool Required = true);

internal sealed class ChannelContext(IReadOnlyDictionary<string, string> values, HttpClient http,
    DateTimeOffset timestamp, string account = "", byte[]? image = null)
{
    public string Get(string key) => values.TryGetValue(key, out var value) ? value : "";
    public HttpClient Http { get; } = http;
    public DateTimeOffset Timestamp { get; } = timestamp;
    public string Account { get; } = account;
    public byte[]? Image { get; } = image;

    public static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(1024 * 1024, ct).ConfigureAwait(false);
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
        return document.RootElement.Clone();
    }
}
