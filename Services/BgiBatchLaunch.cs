using System;
using System.IO;
using System.Linq;
using SoulLink.Relay;

namespace SoulLink.Services;

internal static class BgiBatchLaunch
{
    private const string Start = "start \"\" /b \"%~dp0BetterGI.exe\"";
    private const string Unsupported = "无法确认此批处理如何启动 BetterGI。请选择该账号绑定的 BetterGI.exe。";

    internal sealed record Route(string Exe, string WorkingDirectory, string Arguments, string User)
    {
        internal bool BindingMatches() => BgiSessionLaunch.TryExecutable(BgiPathResolver.GetBoundPath(User), out var bound) &&
            string.Equals(Exe, bound, StringComparison.OrdinalIgnoreCase);
    }

    internal static (Route? Route, string? Error) Resolve(string script, string? arguments, string user)
    {
        bool declaredTask = BgiTaskArguments.HasTaskSwitch(arguments);
        if (!ActionService.IsLocalBatchPath(script)) return (null, declaredTask ? Unsupported : null);
        script = script.Trim().Trim('"');
        string contents;
        try
        {
            using var source = File.OpenRead(script);
            if (source.Length > 64 * 1024) return (null, declaredTask ? Unsupported : null);
            using var reader = new StreamReader(source);
            contents = reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, declaredTask ? Unsupported : null);
        }

        var lines = contents.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool forward = lines.Length == 4 && Equal(lines[2], Start + " %*");
        if (lines.Length != 4 || !Equal(lines[0], "@echo off") || !Equal(lines[1], "cd /d \"%~dp0\" || exit /b 1") ||
            !forward && !Equal(lines[2], Start) || !Equal(lines[3], "exit /b %errorlevel%"))
            return (null, declaredTask || lines.Any(DeclaresLaunch) ? Unsupported : null);

        string rawArguments = arguments ?? "";
        if (rawArguments.Any(char.IsControl) || rawArguments.IndexOfAny(['&', '|', '<', '>', '(', ')', '^', '%', '!']) >= 0)
            return (null, Unsupported);
        string directory = Path.GetDirectoryName(script)!;
        if (!BgiSessionLaunch.TryExecutable(Path.Combine(directory, "BetterGI.exe"), out string exe) || !File.Exists(exe))
            return (null, "批处理同级目录缺少有效的 BetterGI.exe。");
        var route = new Route(exe, directory, forward ? rawArguments : "", user);
        return route.BindingMatches() ? (route, null) : (null, "批处理启动的 BetterGI.exe 与目标账号绑定的路径不一致。");
    }

    private static bool DeclaresLaunch(string line)
    {
        var text = line.AsSpan().TrimStart('@').TrimStart();
        if (!text.Contains("BetterGI.exe", StringComparison.OrdinalIgnoreCase) || text.StartsWith("::", StringComparison.Ordinal))
            return false;
        var firstCommand = text;
        if (ReadWord(ref firstCommand, out _).Equals("rem", StringComparison.OrdinalIgnoreCase)) return false;

        bool quoted = false;
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (!quoted && text[i] == '^') { i++; continue; }
            if (text[i] == '"') quoted = !quoted;
            if (quoted || text[i] is not ('&' or '|' or '(' or ')')) continue;
            if (LaunchesBgi(text[start..i])) return true;
            start = i + 1;
        }
        return LaunchesBgi(text[start..]);
    }

    private static bool LaunchesBgi(ReadOnlySpan<char> command)
    {
        command = command.TrimStart().TrimStart('@');
        var token = ReadWord(ref command, out _);
        if (token.Equals("call", StringComparison.OrdinalIgnoreCase)) token = ReadWord(ref command, out _);
        if (token.Equals("start", StringComparison.OrdinalIgnoreCase))
        {
            bool titleRead = false;
            while (true)
            {
                token = ReadWord(ref command, out bool quoted);
                if (token.StartsWith("/", StringComparison.Ordinal))
                {
                    if (token.Equals("/d", StringComparison.OrdinalIgnoreCase) || token.Equals("/node", StringComparison.OrdinalIgnoreCase) ||
                        token.Equals("/affinity", StringComparison.OrdinalIgnoreCase) || token.Equals("/machine", StringComparison.OrdinalIgnoreCase))
                        ReadWord(ref command, out _);
                    continue;
                }
                if (!quoted || titleRead) break;
                titleRead = true;
            }
        }
        int separator = token.LastIndexOf('\\');
        if (separator >= 0) token = token[(separator + 1)..];
        if (token.StartsWith("%~dp0", StringComparison.OrdinalIgnoreCase)) token = token[5..];
        return token.Equals("BetterGI.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static ReadOnlySpan<char> ReadWord(ref ReadOnlySpan<char> text, out bool quoted)
    {
        text = text.TrimStart();
        quoted = !text.IsEmpty && text[0] == '"';
        int start = quoted ? 1 : 0;
        int end = start;
        while (end < text.Length && (quoted ? text[end] != '"' : !char.IsWhiteSpace(text[end]) && text[end] is not ('<' or '>')))
            end++;
        var word = text[start..end];
        text = text[(quoted && end < text.Length ? end + 1 : end)..];
        return word;
    }

    private static bool Equal(string actual, string expected) => string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
}
