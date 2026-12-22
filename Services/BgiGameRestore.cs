using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using SoulLink.Relay;

namespace SoulLink.Services;

// Used in the target Windows session. An absent or ambiguous game binding must
// leave the desktop alone and allow BetterGI's normal cold-start path.
internal static class BgiGameRestore
{
    internal enum Result { Unbound, NoTarget, AlreadyVisible, Restored, Failed }

    // One budget shared by preflight and the child startup handoff. A successful
    // preflight restore consumes it. Never restart BGI or request foreground here.
    internal sealed class Handoff(Func<bool?> minimized, Func<bool> restore)
    {
        internal bool Finished { get; private set; }

        internal Result? Observe(CancellationToken ct)
        {
            if (Finished) return null;
            var state = ct.IsCancellationRequested ? null : minimized();
            if (state == false) return null;
            Finished = true;
            return state == null ? Result.NoTarget : Restore(minimized, restore, ct);
        }
    }

    internal static string? ReadGame(string bgiExe)
    {
        try
        {
            var root = Path.GetDirectoryName(bgiExe)!;
            var user = Path.Combine(root, "User");
            var file = Path.Combine(user, "config.json");
            if (!Directory.Exists(user) || !File.Exists(file) ||
                ((File.GetAttributes(root) | File.GetAttributes(user) | File.GetAttributes(file)) &
                    FileAttributes.ReparsePoint) != 0) return null;
            using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > 8 * 1024 * 1024) return null;
            using var json = JsonDocument.Parse(stream, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (!json.RootElement.TryGetProperty("genshinStartConfig", out var block) ||
                !block.TryGetProperty("installPath", out var value) || value.ValueKind != JsonValueKind.String ||
                !SessionExplorer.TryNormalizePath(value.GetString()?.Trim().Replace('/', '\\'), out var path) ||
                !RdpFileDropProtocol.IsLocalDrive(Path.GetPathRoot(path)!)) return null;

            if (Directory.Exists(path))
            {
                var domestic = Path.Combine(path, "YuanShen.exe");
                var global = Path.Combine(path, "GenshinImpact.exe");
                if (File.Exists(domestic) == File.Exists(global)) return null;
                path = File.Exists(domestic) ? domestic : global;
            }
            string name = Path.GetFileName(path);
            if (!name.Equals("YuanShen.exe", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("GenshinImpact.exe", StringComparison.OrdinalIgnoreCase)) return null;
            var folder = Path.GetDirectoryName(path)!;
            var data = Path.Combine(folder, Path.GetFileNameWithoutExtension(path) + "_Data");
            return File.Exists(path) && Directory.Exists(data) &&
                ((File.GetAttributes(folder) | File.GetAttributes(path) | File.GetAttributes(data)) & FileAttributes.ReparsePoint) == 0
                ? path : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or InvalidOperationException or NotSupportedException) { return null; }
    }

    // A null observation means the original window or its authorization was lost.
    // Issue one asynchronous, non-activating restore and verify the same window.
    internal static Result Restore(Func<bool?> minimized, Func<bool> restore, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || minimized() is not { } initial) return Result.NoTarget;
        if (!initial) return Result.AlreadyVisible;
        if (ct.IsCancellationRequested || !restore()) return Result.Failed;
        for (int i = 0; i < 30 && !ct.IsCancellationRequested; i++)
        {
            if (minimized() is not { } iconic) return Result.Failed;
            if (!iconic) return Result.Restored;
            if (ct.WaitHandle.WaitOne(50)) break;
        }
        return Result.Failed;
    }
}
