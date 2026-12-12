using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SoulLink.Plugins;

namespace SoulLink.Services;

// The HTML response and its version must always describe the same rendered template.
internal sealed class WebIndexCache(string path, string embedded) : IDisposable
{
    internal sealed record Page(string Version, byte[] Bytes);

    private readonly Lock gate = new();
    private FileSystemWatcher? watcher;
    private long revision;
    private long retryWatchAt;
    private int watchFailed;
    private (long Revision, long Written, long Length) stamp;
    private DesktopPluginWebPage? fragments;
    private Page? current;
    private bool disposed;

    internal Page Read(DesktopPluginWebPage? module)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (Interlocked.Exchange(ref watchFailed, 0) != 0)
            {
                watcher?.Dispose();
                watcher = null;
                retryWatchAt = 0;
            }
            if (watcher == null && Environment.TickCount64 >= retryWatchAt)
            {
                Interlocked.Increment(ref revision);
                retryWatchAt = Environment.TickCount64 + 30_000;
                StartWatching();
            }
            long observed = Interlocked.Read(ref revision);
            var file = new FileInfo(path);
            var next = (observed, file.Exists ? file.LastWriteTimeUtc.Ticks : 0L, file.Exists ? file.Length : -1L);
            if (current != null && stamp == next && fragments == module) return current;

            string shell = embedded;
            bool readable = true;
            if (file.Exists)
            {
                try
                {
                    string candidate = File.ReadAllText(path, Encoding.UTF8);
                    // A stale sidecar from an older installation must not mask the current shell.
                    const string layout = "<meta name=\"soullink-layout\" content=\"glass-4\">";
                    if (candidate.Length > 100 && candidate.Contains("/* DESKTOP_PLUGIN_SCRIPT */", StringComparison.Ordinal)
                        && (!embedded.Contains(layout, StringComparison.Ordinal) || candidate.Contains(layout, StringComparison.Ordinal)))
                        shell = candidate;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { readable = false; }
            }
            string html = shell.Replace("/* DESKTOP_PLUGIN_STYLES */", module?.Styles ?? "", StringComparison.Ordinal)
                .Replace("<!-- DESKTOP_PLUGIN_NAV -->", module?.Navigation ?? "", StringComparison.Ordinal)
                .Replace("<!-- DESKTOP_PLUGIN_MARKUP -->", module?.Markup ?? "", StringComparison.Ordinal)
                .Replace("/* DESKTOP_PLUGIN_SCRIPT */", module?.Script ?? "", StringComparison.Ordinal);
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(html));
            string version = Convert.ToHexStringLower(hash.AsSpan(0, 6));
            var result = new Page(version, Encoding.UTF8.GetBytes(html.Replace("__SOULLINK_PAGE_VERSION__", version, StringComparison.Ordinal)));
            current = readable ? result : null;
            stamp = next;
            fragments = module;
            return result;
        }
    }

    private void StartWatching()
    {
        FileSystemWatcher? candidate = null;
        try
        {
            candidate = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path));
            candidate.NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime;
            candidate.Changed += FileChanged;
            candidate.Created += FileChanged;
            candidate.Deleted += FileChanged;
            candidate.Renamed += FileChanged;
            candidate.Error += (_, _) => Interlocked.Exchange(ref watchFailed, 1);
            candidate.EnableRaisingEvents = true;
            watcher = candidate;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            candidate?.Dispose();
        }
    }

    private void FileChanged(object sender, FileSystemEventArgs e) => Interlocked.Increment(ref revision);

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            watcher?.Dispose();
            watcher = null;
            fragments = null;
            current = null;
        }
    }
}
