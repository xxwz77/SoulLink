using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace SoulLink.Agent;

internal sealed record LanAgentConfiguration(Uri Server, byte[] CertificatePin, string Token, string AccountId,
    string LogDirectory, HashSet<string> Programs, Dictionary<string, string[]> ProgramArguments, SecurityIdentifier Owner,
    int SessionId, string StateDirectory, string RdpHost)
{
    internal const string FileName = "局域网配对.json";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record PairingFile(string ServerUrl, string CertificateSha256, string Token, string AccountId,
        string WindowsUser, string BgiLogDirectory, string[] AllowedPrograms, Dictionary<string, string[]> AllowedProgramArguments,
        string RdpHost);

    internal static LanAgentConfiguration Load(string path)
    {
        PairingFile settings;
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length is <= 0 or > 65536) throw Invalid("配对文件为空或过大。");
            settings = JsonSerializer.Deserialize<PairingFile>(file, Json) ?? throw Invalid("配对文件为空。");
        }
        catch (JsonException) { throw Invalid("配对文件的 JSON 格式无效。"); }

        if (!Uri.TryCreate(settings.ServerUrl, UriKind.Absolute, out var server) || server.Scheme != Uri.UriSchemeHttps
            || server.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)
            || server.UserInfo.Length != 0 || server.AbsolutePath != "/" || server.Query.Length != 0 || server.Fragment.Length != 0)
            throw Invalid("serverUrl 必须是 A 端的 HTTPS 地址和端口。");
        if (settings.CertificateSha256?.Length != 64 || !settings.CertificateSha256.All(Uri.IsHexDigit))
            throw Invalid("certificateSha256 必须是 64 位十六进制证书指纹。");
        if (settings.Token is not { Length: >= 32 and <= 128 } || !settings.Token.All(IsBase64Url))
            throw Invalid("token 无效，请重新从 A 端导出配对文件。");
        if (settings.AccountId is not { Length: >= 1 and <= 128 } || !settings.AccountId.All(IsBase64Url))
            throw Invalid("accountId 无效，请重新从 A 端导出配对文件。");

        using var identity = WindowsIdentity.GetCurrent();
        using var current = Process.GetCurrentProcess();
        string expected = settings.WindowsUser?.Trim() ?? "";
        string actual = identity.Name;
        if (expected.StartsWith(@".\", StringComparison.Ordinal)) expected = Environment.MachineName + expected[1..];
        if (!expected.Contains('\\')) actual = actual[(actual.LastIndexOf('\\') + 1)..];
        if (identity.User is not SecurityIdentifier owner || owner.IsWellKnown(WellKnownSidType.LocalSystemSid)
            || current.SessionId <= 0 || expected.Length == 0 || !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            throw Invalid("请使用配对文件 windowsUser 指定的 Windows 用户登录并启动代理。");

        string logDirectory = string.IsNullOrWhiteSpace(settings.BgiLogDirectory) ? "" : LocalPath(settings.BgiLogDirectory, "bgiLogDirectory");
        var programs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string exe in settings.AllowedPrograms ?? Array.Empty<string>())
        {
            string fullPath = LocalPath(exe, "allowedPrograms");
            if (!Path.GetExtension(fullPath).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw Invalid("allowedPrograms 只接受本机 .exe 的完整路径。");
            programs.Add(fullPath);
        }
        var arguments = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (settings.AllowedProgramArguments != null)
        {
            foreach (var (exe, lines) in settings.AllowedProgramArguments)
            {
                string fullPath = LocalPath(exe, "allowedProgramArguments");
                if (!programs.Contains(fullPath) || lines == null
                    || lines.Any(line => string.IsNullOrWhiteSpace(line) || line.Length > 2048 || line.Any(char.IsControl))
                    || !arguments.TryAdd(fullPath, lines))
                    throw Invalid("allowedProgramArguments 必须为已允许的程序列出完整、非空的参数行（每行最多 2048 个字符）。");
            }
        }

        string scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(settings.AccountId)));
        string stateDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SoulLink", "LanAgent", scope[..32]);
        return new(server, Convert.FromHexString(settings.CertificateSha256), settings.Token, settings.AccountId,
            logDirectory, programs, arguments, owner, current.SessionId, stateDirectory,
            Services.RdpSessionOperation.NormalizeHost(settings.RdpHost));
    }

    private static bool IsBase64Url(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';

    private static string LocalPath(string value, string field)
    {
        string path = value?.Trim() ?? "";
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('\\' or '/')
            || path.AsSpan(2).Contains(':') || path.IndexOfAny(['"', '*', '?', '<', '>', '|']) >= 0 || path.Any(char.IsControl))
            throw Invalid(field + " 必须是 B 端本机磁盘的完整路径。");

        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (new DriveInfo(Path.GetPathRoot(path)).DriveType == DriveType.Network)
            throw Invalid(field + " 必须位于 B 端本机磁盘。");
        return path;
    }

    internal static void VerifyLocalPath(string path)
    {
        if (new DriveInfo(Path.GetPathRoot(path)).DriveType == DriveType.Network)
            throw Invalid("配对路径已映射到网络驱动器。");
        for (string item = path; item != null; item = Path.GetDirectoryName(item))
        {
            if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0)
                throw Invalid("配对路径不能经过符号链接或目录联接。");
        }
    }

    private static InvalidDataException Invalid(string message) => new(message);
}
