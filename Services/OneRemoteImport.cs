using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using SoulLink.Models;

namespace SoulLink.Services;

internal static class OneRemoteImport
{
    internal sealed class Row(Account? account, string label, string detail, string? warning, string? error)
    {
        public Account? Account { get; } = account;
        public string Label { get; } = label;
        public string Detail { get; } = detail;
        public string? Warning { get; } = warning;
        public string? Error { get; } = error;
    }

    internal static List<Row> Read(string path, IEnumerable<Account> existing)
    {
        using var stream = File.OpenRead(path);
        Span<byte> prefix = stackalloc byte[3];
        if (stream.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false) != prefix.Length ||
            !prefix.SequenceEqual("\uFEFF"u8))
            stream.Position = 0;

        try
        {
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("1Remote 导出文件应包含连接列表。");

            var saved = new HashSet<string>(existing.Select(ConnectionKey), StringComparer.OrdinalIgnoreCase);
            var imported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rows = new List<Row>();
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                string fallback = $"第 {rows.Count + 1} 条连接";
                try { rows.Add(ReadRow(entry, fallback, saved, imported)); }
                catch (InvalidOperationException) { rows.Add(new Row(null, fallback, "", null, "连接包含无效字符。")); }
            }
            return rows;
        }
        catch (JsonException)
        {
            throw new InvalidDataException("文件不是有效的 1Remote JSON 导出。");
        }
    }

    private static Row ReadRow(JsonElement entry, string fallback, HashSet<string> saved, HashSet<string> imported)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            return new Row(null, fallback, "", null, "连接条目的格式无效。");

        string displayName = ReadText(entry, "DisplayName").Trim();
        if (displayName.Any(char.IsControl)) displayName = "";
        string label = displayName.Length == 0 ? fallback : displayName;
        if (!ReadText(entry, "Protocol").Trim().Equals("RDP", StringComparison.OrdinalIgnoreCase))
            return new Row(null, label, "", null, "仅支持导入 RDP 连接。");

        string host = NormalizeHost(ReadText(entry, "Address"));
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
            return new Row(null, label, "", null, "RDP 地址无效。");
        if (!TryReadPort(entry, out int port))
            return new Row(null, label, "", null, "RDP 端口须为 1–65535。");

        string username = ReadText(entry, "UserName").Trim();
        if (username.Length == 0 || username.Any(char.IsControl))
            return new Row(null, label, "", null, "Windows 登录名缺失或无效。");
        string domain = ReadText(entry, "Domain").Trim();
        if (domain.Length > 0 && !username.Contains('\\') && !username.Contains('@'))
        {
            if (domain.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '\\' or '@'))
                return new Row(null, label, "", null, "Windows 登录域无效。");
            username = $"{domain}\\{username}";
        }
        if (displayName.Length == 0) label = username;

        var account = new Account
        {
            RdpHost = host,
            RdpPort = port,
            UserName = username,
            RdpUserName = username,
            DisplayName = displayName
        };
        var warnings = new List<string>();
        int? width = ReadNumber(entry, "RdpWidth");
        int? height = ReadNumber(entry, "RdpHeight");
        if (width is >= 200 and <= 8192 && height is >= 200 and <= 8192)
        {
            account.RdpWidth = width.Value;
            account.RdpHeight = height.Value;
        }
        else
            warnings.Add($"沿用默认分辨率 {account.RdpWidth}×{account.RdpHeight}。");

        string endpoint = host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
        string detail = $"{endpoint} · {username} · {account.RdpWidth}×{account.RdpHeight}";
        string key = ConnectionKey(account);
        if (saved.Contains(key))
            return new Row(null, label, detail, null, "已有相同地址、端口和登录名的账号。");
        if (imported.Contains(key))
            return new Row(null, label, detail, null, "文件中已有相同地址、端口和登录名的连接。");

        bool customRoute = !string.IsNullOrWhiteSpace(ReadText(entry, "GatewayHostName")) ||
            !string.IsNullOrWhiteSpace(ReadText(entry, "LoadBalanceInfo"));
        if (customRoute) warnings.Add("网关或负载均衡设置未导入，请确认可直连。");
        bool manualPassword = IsEnabled(entry, "AskPasswordWhenConnect") || IsEnabled(entry, "UsePrivateKeyForConnect") ||
            !string.IsNullOrWhiteSpace(ReadText(entry, "InheritedCredentialName")) || customRoute;
        string password = manualPassword ? "" : ReadText(entry, "Password");
        if (password.Length == 0)
            warnings.Add("请在导入后手动填写密码。");
        else
        {
            try { ConfigStore.SetPassword(account, password); }
            catch (InvalidOperationException) { return new Row(null, label, detail, null, "无法保护此连接的登录密码。"); }
        }

        imported.Add(key);
        return new Row(account, label, detail, warnings.Count == 0 ? null : string.Join(" ", warnings), null);
    }

    internal static string ConnectionKey(Account account) =>
        $"{NormalizeHost(account.RdpHost)}\0{(account.RdpPort > 0 ? account.RdpPort : 3389)}\0{account.EffectiveRdpUserName.Trim()}";

    private static string NormalizeHost(string? value)
    {
        string host = (value ?? "").Trim();
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        host = host.TrimEnd('.');
        if (IPAddress.TryParse(host, out var address))
            return (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
        return host;
    }

    private static bool TryReadPort(JsonElement entry, out int port)
    {
        port = 3389;
        if (!entry.TryGetProperty("Port", out var value) || value.ValueKind == JsonValueKind.Null ||
            (value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString()))) return true;
        int? number = ReadNumber(value);
        if (number is not (>= 1 and <= 65535)) return false;
        port = number.Value;
        return true;
    }

    private static int? ReadNumber(JsonElement entry, string key) =>
        entry.TryGetProperty(key, out var value) ? ReadNumber(value) : null;

    private static int? ReadNumber(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetInt32(out int number) => number,
        JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) => number,
        _ => null
    };

    private static string ReadText(JsonElement entry, string key) =>
        entry.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static bool IsEnabled(JsonElement entry, string key) =>
        entry.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
}
