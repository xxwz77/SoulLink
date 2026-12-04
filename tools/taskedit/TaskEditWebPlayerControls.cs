using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;

namespace SoulLink.TaskEdit;

internal sealed partial class TaskEditServer
{
    private const string PlayerControlsPath = "/api/web-player-controls/";
    private const int MaxPlayerControlsBytes = 16 * 1024;
    private static readonly object PlayerControlsGate = new();
    private static readonly JsonSerializerOptions PlayerControlsJson = new(JsonSerializerDefaults.Web);
    private sealed record PlayerControlsSnapshot(string Revision, JsonElement? Value);

    private async Task<bool> TryHandleWebPlayerControlsAsync(HttpListenerContext ctx, string path, CancellationToken ct)
    {
        if (!path.StartsWith(PlayerControlsPath, StringComparison.OrdinalIgnoreCase)) return false;

        ctx.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        string section = path[PlayerControlsPath.Length..];
        if (section is not ("layout" or "shortcuts"))
        {
            await PlayerControlsErrorAsync(ctx, 404, "没有此移动端控制设置").ConfigureAwait(false);
            return true;
        }

        string file = Path.Combine(AppIdentity.DataDir, "web-player-controls", section + ".json");
        try
        {
            if (ctx.Request.HttpMethod == "GET")
            {
                PlayerControlsSnapshot saved;
                lock (PlayerControlsGate) saved = ReadPlayerControls(file, section);
                await WriteJsonAsync(ctx, JsonSerializer.Serialize(saved, PlayerControlsJson)).ConfigureAwait(false);
            }
            else if (ctx.Request.HttpMethod != "POST")
            {
                ctx.Response.Headers["Allow"] = "GET, POST";
                await PlayerControlsErrorAsync(ctx, 405, "此设置只支持 GET 和 POST").ConfigureAwait(false);
            }
            else if (ctx.Request.Headers["X-SoulLink-Web-Controls"] != "1")
            {
                // A cross-origin browser cannot add the required header without CORS permission.
                await PlayerControlsErrorAsync(ctx, 403, "需要同源的网页设置请求").ConfigureAwait(false);
            }
            else
            {
                await SavePlayerControlsAsync(ctx, file, section, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is IOException or UnauthorizedAccessException or JsonException or OperationCanceledException)
        {
            await PlayerControlsErrorAsync(ctx, 503, "移动端控制设置暂不可用").ConfigureAwait(false);
        }
        return true;
    }

    private static async Task SavePlayerControlsAsync(HttpListenerContext ctx, string file, string section,
        CancellationToken ct)
    {
        var request = ctx.Request;
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) ||
            !string.Equals(type.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            await PlayerControlsErrorAsync(ctx, 415, "设置请求需要 JSON").ConfigureAwait(false);
            return;
        }
        if (request.ContentLength64 > MaxPlayerControlsBytes)
        {
            await PlayerControlsErrorAsync(ctx, 413, "控制设置过大").ConfigureAwait(false);
            return;
        }

        var bytes = new byte[(request.ContentLength64 < 0 ? MaxPlayerControlsBytes : (int)request.ContentLength64) + 1];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        int count = await request.InputStream.ReadAtLeastAsync(bytes, bytes.Length, false, deadline.Token)
            .ConfigureAwait(false);
        if (count == bytes.Length)
        {
            await PlayerControlsErrorAsync(ctx, 413, "控制设置过大").ConfigureAwait(false);
            return;
        }

        PlayerControlsSnapshot draft = null;
        try
        {
            draft = JsonSerializer.Deserialize<PlayerControlsSnapshot>(bytes.AsSpan(0, count), PlayerControlsJson);
        }
        catch (JsonException) { }
        if (!IsValidPlayerControls(draft, section))
        {
            await PlayerControlsErrorAsync(ctx, 400, "控制设置格式不正确").ConfigureAwait(false);
            return;
        }

        PlayerControlsSnapshot result;
        bool saved;
        lock (PlayerControlsGate)
        {
            result = ReadPlayerControls(file, section);
            saved = result.Revision == draft.Revision;
            if (saved)
            {
                result = new PlayerControlsSnapshot(Guid.NewGuid().ToString("N"), draft.Value);
                WritePlayerControls(file, result);
            }
        }
        await WriteJsonAsync(ctx, JsonSerializer.Serialize(result, PlayerControlsJson), saved ? 200 : 409)
            .ConfigureAwait(false);
    }

    private static PlayerControlsSnapshot ReadPlayerControls(string file, string section)
    {
        if (!File.Exists(file)) return new PlayerControlsSnapshot("0", null);
        using var stream = File.OpenRead(file);
        if (stream.Length > MaxPlayerControlsBytes) throw new IOException("Saved web controls exceed their size limit.");
        var result = JsonSerializer.Deserialize<PlayerControlsSnapshot>(stream, PlayerControlsJson);
        if (!IsValidPlayerControls(result, section) || result.Revision == "0")
            throw new JsonException("Invalid stored web controls.");
        return result;
    }

    private static void WritePlayerControls(string file, PlayerControlsSnapshot value)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(value, PlayerControlsJson);
        if (json.Length > MaxPlayerControlsBytes) throw new IOException("Saved web controls exceed their size limit.");
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, json);
            File.Move(temporary, file, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static bool IsValidPlayerControls(PlayerControlsSnapshot saved, string section)
    {
        if (saved == null || (saved.Revision != "0" && !Guid.TryParseExact(saved.Revision, "N", out _)))
            return false;
        if (saved.Value is not JsonElement value) return false;
        return section == "layout" ? IsValidMobileLayout(value) : IsValidMobileShortcuts(value);
    }

    private static bool IsValidMobileLayout(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("stick", out var stick) ||
            (stick.ValueKind != JsonValueKind.Null && !IsValidControlAnchor(stick)) ||
            !IsValidGameControlScale(value, "stickSize") ||
            !IsValidGameStick(value) ||
            !value.TryGetProperty("buttons", out var buttons) || buttons.ValueKind != JsonValueKind.Array ||
            buttons.GetArrayLength() > 49)
            return false;

        foreach (var button in buttons.EnumerateArray())
        {
            if (!TryReadControlLabelAndKey(button, 12, out string key) || !IsValidButtonKey(key) ||
                !IsValidGameControlScale(button, "size") || !button.TryGetProperty("anchor", out var anchor))
                return false;
            if (anchor.ValueKind != JsonValueKind.Null)
            {
                if (!IsValidControlAnchor(anchor)) return false;
            }
            else if (!button.TryGetProperty("slot", out var slot) || slot.ValueKind != JsonValueKind.Number ||
                !slot.TryGetInt32(out int number) || number is < 0 or > 3)
                return false;
        }
        return true;
    }

    private static bool IsValidGameControlScale(JsonElement value, string property) =>
        !value.TryGetProperty(property, out var scale) ||
        (scale.ValueKind == JsonValueKind.Number && scale.TryGetDouble(out double size) && size is >= 0.65 and <= 1.60);

    private static bool IsValidGameStick(JsonElement value)
    {
        if (value.TryGetProperty("stickLabel", out var label) &&
            (label.ValueKind != JsonValueKind.String || label.GetString().Length > 12))
            return false;
        if (!value.TryGetProperty("stickKeys", out var keys)) return true;
        if (keys.ValueKind != JsonValueKind.Array || keys.GetArrayLength() != 4) return false;
        foreach (var key in keys.EnumerateArray())
            if (key.ValueKind != JsonValueKind.String || InputKeys.ParseVk(key.GetString()) == 0)
                return false;
        return true;
    }

    private static bool IsValidMobileShortcuts(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 32) return false;
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var shortcut in value.EnumerateArray())
            if (!TryReadControlLabelAndKey(shortcut, 24, out string key) || !IsValidKeyChord(key) || !added.Add(key))
                return false;
        return true;
    }

    private static bool TryReadControlLabelAndKey(JsonElement entry, int maxLabel, out string key)
    {
        key = "";
        if (entry.ValueKind != JsonValueKind.Object ||
            !entry.TryGetProperty("label", out var label) || label.ValueKind != JsonValueKind.String ||
            label.GetString().Length > maxLabel ||
            !entry.TryGetProperty("key", out var keyEntry) || keyEntry.ValueKind != JsonValueKind.String)
            return false;
        key = keyEntry.GetString();
        return key.Length is > 0 and <= 48;
    }

    private static bool IsValidControlAnchor(JsonElement anchor)
    {
        if (anchor.ValueKind != JsonValueKind.Array || anchor.GetArrayLength() != 2) return false;
        foreach (var coordinate in anchor.EnumerateArray())
            if (coordinate.ValueKind != JsonValueKind.Number || !coordinate.TryGetDouble(out double value) ||
                !double.IsFinite(value) || value is < 0 or > 1)
                return false;
        return true;
    }

    private static bool IsValidButtonKey(string key) =>
        key is "MouseLeft" or "MouseMiddle" or "MouseRight" or "MouseX1" or "MouseX2" or "WheelUp" or "WheelDown" ||
        InputKeys.ParseVk(key) != 0;

    private static bool IsValidKeyChord(string key)
    {
        string[] parts = key.Split('+');
        ushort lastKey = InputKeys.ParseVk(parts[^1]);
        if (parts.Length > 4 || lastKey == 0 || (parts.Length > 1 && lastKey is 0x10 or 0x11 or 0x12 or 0x5B))
            return false;

        int previous = 0;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            int order = parts[i] switch { "Ctrl" => 1, "Alt" => 2, "Shift" => 3, "Win" => 4, _ => 0 };
            if (order <= previous) return false;
            previous = order;
        }
        return true;
    }

    private static Task PlayerControlsErrorAsync(HttpListenerContext ctx, int status, string message) =>
        WriteJsonAsync(ctx, JsonSerializer.Serialize(new { error = message }), status);
}
