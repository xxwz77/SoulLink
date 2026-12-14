using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.CoopSeat;

internal sealed partial class DebugShots
{
    private const string Prefix = ".soullink-worker-";
    private const string Suffix = ".done";
    private static readonly Version WorkerVersion = new(typeof(DebugShots).Assembly.GetName().Version!.ToString(3));

    // Publish the marker only after the encoder and final frame have finished.
    private static void MarkCompleted(string folder)
    {
        try
        {
            using var marker = new FileStream(Path.Combine(folder, Prefix + WorkerVersion + Suffix),
                FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            File.SetAttributes(marker.Name, FileAttributes.Hidden);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static void CleanPreviousRuns()
    {
        if (DebugScreenshotPath.PreferredFor(Environment.UserName) is { } parent) CleanFolder(parent);
    }

    private static void CleanFolder(string parent)
    {
        var pins = new Stack<SafeFileHandle>();
        try
        {
            foreach (var part in DirectoryChain(parent)) pins.Push(PinDirectory(part));
            foreach (var folder in new DirectoryInfo(parent).EnumerateDirectories())
            {
                if (!Regex.IsMatch(folder.Name, @"\A[0-9]{8}-[0-9]{6}-[0-9]{3}-[0-9]+-[a-f0-9]{32}\z")) continue;
                try { CleanRun(folder); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        finally { while (pins.TryPop(out var pin)) pin.Dispose(); }
    }

    private static void CleanRun(DirectoryInfo folder)
    {
        using (PinDirectory(folder.FullName))
        {
            var markers = folder.GetFiles(Prefix + "*" + Suffix);
            if (markers is not [var marker] || (marker.Attributes & FileAttributes.ReparsePoint) != 0 ||
                marker.Length != 0 || marker.Name.Length <= Prefix.Length + Suffix.Length ||
                !Version.TryParse(marker.Name.AsSpan(Prefix.Length, marker.Name.Length - Prefix.Length - Suffix.Length), out var version) ||
                version.Build < 0 || version.Revision >= 0 || version >= WorkerVersion) return;

            // Validate the entire run before deleting anything. Never recurse or follow a link.
            var frames = folder.GetFileSystemInfos().Where(file => file.Name != marker.Name).ToArray();
            if (frames.Any(file => (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                !Regex.IsMatch(file.Name, @"\A[0-9]{6}-[0-9]{3}_[a-zA-Z0-9._-]*(\.jpg|_(end|failed)\.png)\z"))) return;
            foreach (var frame in frames) File.Delete(frame.FullName);
            marker.Delete();
        }
        folder.Delete(recursive: false);
    }
}
