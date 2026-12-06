namespace SoulLink.Services;

internal static class ApplicationLog
{
    internal static void Write(string component, string message, string session) => throw new InvalidOperationException("Isolation fixture must not close a real process.");
}

internal static class BrokerSecurity
{
    internal static (int SessionId, string Sid) InspectProcess(int pid) => throw new NotSupportedException();
}

internal static class BgiLogWatcher
{
    internal sealed record LogInstance(string LogFile);
    internal static Dictionary<int, LogInstance> Discover() => [];
    internal static (string text, int lines) TailLines(string path, int limit) => ("", 0);
}

internal sealed record RelayClient(bool IsConnected, bool Ok)
{
    internal static RelayClient? FindBySession(int sessionId) => null;
    internal Task<RelayClient?> KeyAsync(string hotkey, int count) => Task.FromResult<RelayClient?>(null);
    internal Task<RelayClient?> SendAsync(object request, int timeoutMs, CancellationToken ct, Func<bool> authorize)
        => Task.FromResult<RelayClient?>(null);
}

internal sealed record HotkeySpec(uint Key)
{
    internal static HotkeySpec? Parse(string key) => null;
}

internal static class BgiPathResolver
{
    internal static string Normalize(string? path) => path ?? "";
    internal static string GetPath(string user) => "";
}

internal static class AccountStateCenter
{
    internal sealed record State(int SessionId, string UserName);
    internal static State[] All() => [];
}

internal sealed record BgiDataCenter(string CancelTaskHotkey)
{
    internal static BgiDataCenter Refresh(string user) => new("");
}

internal static class App
{
    internal sealed record Account(string UserName);
    internal sealed record Settings(Account[] Accounts);
    internal static Settings Config { get; } = new([]);
    internal static void AppendErrorLog(string message, Exception? exception) { }
}
