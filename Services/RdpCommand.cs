using System;
using System.Linq;
using SoulLink.Models;

namespace SoulLink.Services;

internal enum RdpCommandOperation { Connect, Disconnect, Logoff, Restart }

internal sealed record RdpCommand(RdpCommandOperation Operation, string Account)
{
    internal const string Verb = "rdp";
    internal const string HostSwitch = "--rdp-command-host";
    internal const string Usage = "用法：SoulLink.exe rdp connect|disconnect|logoff|restart <Windows 账号>";

    internal static string[] WithoutIdentity(string[] args) =>
        args.Where(arg => !arg.StartsWith("--identity=", StringComparison.OrdinalIgnoreCase)).ToArray();

    internal static RdpCommand? Parse(string? operation, string? account)
    {
        RdpCommandOperation? kind = operation?.ToLowerInvariant() switch
        {
            "connect" => RdpCommandOperation.Connect,
            "disconnect" => RdpCommandOperation.Disconnect,
            "logoff" => RdpCommandOperation.Logoff,
            "restart" => RdpCommandOperation.Restart,
            _ => null
        };
        if (kind == null || string.IsNullOrWhiteSpace(account) || account.StartsWith('-') || account.Any(char.IsControl))
            return null;
        return new(kind.Value, account.Trim());
    }

    internal InvokeRequest ToRequest() => new() { RdpOperation = Operation.ToString(), RdpAccount = Account };

    internal static IpcResponse Response(int exitCode, string message) =>
        new() { Command = Verb, ExitCode = exitCode, Ok = exitCode == 0, Message = message };
}
