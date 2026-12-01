namespace SoulLink.Services;

internal static class WebAccessPolicy
{
    internal static bool IsValidPort(int port) => port is >= 1024 and <= 65535;

    internal static bool CanEnable(int port, string? password)
        => IsValidPort(port) && !string.IsNullOrWhiteSpace(password);

    internal static bool IsEnabled(bool? configured, int port, string? password)
        => configured != false && CanEnable(port, password);
}
