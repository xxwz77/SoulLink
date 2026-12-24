using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SoulLink.RemoteClient;

internal sealed class ClientSettings
{
    internal static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SoulLink.RemoteClient");
    private static readonly string FilePath = Path.Combine(DirectoryPath, "settings.json");

    public string Route { get; set; } = "lan";
    public bool MenuOpen { get; set; } = true;
    public string Theme { get; set; } = "classic";
    public bool Lightweight { get; set; }
    public bool GameMode { get; set; }
    public double? ToolbarRight { get; set; }
    public double? ToolbarTop { get; set; }
    public Dictionary<string, ConnectionSettings> Connections { get; init; } = new(StringComparer.Ordinal);

    internal ConnectionSettings ForRoute(string route)
    {
        if (!Connections.TryGetValue(route, out var settings))
            Connections[route] = settings = new();
        return settings;
    }

    internal static ClientSettings Load()
    {
        try
        {
            if (new FileInfo(FilePath).Length < 65_536 &&
                JsonSerializer.Deserialize<ClientSettings>(File.ReadAllBytes(FilePath)) is { Connections: not null } settings)
                return settings;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { }
        return new();
    }

    internal void Save()
    {
        string temporary = Path.Combine(DirectoryPath, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(this));
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}

internal sealed class ConnectionSettings
{
    public string Address { get; set; } = "";
    public string Username { get; set; } = "";
    public string ProtectedPassword { get; set; } = "";
    public string Device { get; set; } = "";
    public string Session { get; set; } = "";

    internal string ReadPassword()
    {
        if (string.IsNullOrEmpty(ProtectedPassword)) return "";
        byte[]? clear = null;
        try
        {
            clear = ProtectedData.Unprotect(Convert.FromBase64String(ProtectedPassword), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(clear);
        }
        catch (Exception error) when (error is CryptographicException or FormatException) { return ""; }
        finally { if (clear != null) CryptographicOperations.ZeroMemory(clear); }
    }

    internal void StorePassword(string password)
    {
        if (password.Length == 0)
        {
            ProtectedPassword = "";
            return;
        }
        byte[] clear = Encoding.UTF8.GetBytes(password);
        try
        {
            ProtectedPassword = Convert.ToBase64String(ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException) { ProtectedPassword = ""; }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }
}
