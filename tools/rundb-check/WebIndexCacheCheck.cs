using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SoulLink.Plugins;
using SoulLink.Services;

internal static class WebIndexCacheCheck
{
    internal static int Run(string templatePath)
    {
        var dir = Directory.CreateTempSubdirectory("SoulLink-WebCache-");
        string path = Path.Combine(dir.FullName, "web-index.html");
        string embedded = File.ReadAllText(templatePath);
        var cache = new WebIndexCache(path, embedded);
        try
        {
            var fallback = cache.Read(null);
            var module = new DesktopPluginWebPage(".hot{}", "<li>hot</li>", "<p>hot</p>", "hot();");
            var enabled = cache.Read(module);
            Check(!ReferenceEquals(fallback, enabled) && enabled.Version != fallback.Version, "module enable");
            Check(Encoding.UTF8.GetString(enabled.Bytes).Contains(module.Navigation), "rendered module");
            var updated = cache.Read(module with { Styles = ".changed{}" });
            Check(updated.Version != enabled.Version && cache.Read(null).Version == fallback.Version, "module update and removal");

            string first = "<!-- a -->" + embedded;
            string second = "<!-- b -->" + embedded;
            File.WriteAllText(path, first);
            var original = cache.Read(null);
            byte[] reference = LegacyRender(path);
            Check(original.Version != fallback.Version && original.Bytes.AsSpan().SequenceEqual(reference), "override and byte-for-byte compatibility");
            string staged = Path.Combine(dir.FullName, "staged");
            File.WriteAllText(staged, second);
            File.SetLastWriteTimeUtc(staged, File.GetLastWriteTimeUtc(path));
            File.Move(staged, path, true);
            Check(SpinWait.SpinUntil(() => cache.Read(null).Version != original.Version, TimeSpan.FromSeconds(5)), "atomic same-size and timestamp replacement");
            var replaced = cache.Read(null);
            Check(replaced.Bytes.AsSpan().SequenceEqual(LegacyRender(path)), "version matches replacement payload");
            Parallel.For(0, 32, _ => Check(cache.Read(null).Version == replaced.Version, "concurrent readers"));
            Check(ReferenceEquals(cache.Read(null), cache.Read(null)), "reuse rendered response");
            Measure("render from disk", () => LegacyRender(path));
            Measure("cached page", () => cache.Read(null).Bytes);
            Measure("version from disk", () => LegacyVersion(path, out _));
            Measure("cached version", () => cache.Read(null).Version);

            File.WriteAllText(path, "incomplete");
            Check(cache.Read(null).Version == fallback.Version, "invalid override");
            File.Delete(path);
            Check(cache.Read(null).Version == fallback.Version, "override removal");
            cache.Dispose();
            try { cache.Read(null); throw new InvalidOperationException("closed server restarted the file watcher"); }
            catch (ObjectDisposedException) { }
            using var restarted = new WebIndexCache(path, embedded);
            Check(restarted.Read(module).Version == enabled.Version, "host restart");
            return 0;
        }
        finally
        {
            cache.Dispose();
            dir.Delete(recursive: true);
        }
    }

    private static byte[] LegacyRender(string path)
    {
        string version = LegacyVersion(path, out string html);
        return Encoding.UTF8.GetBytes(html.Replace("__SOULLINK_PAGE_VERSION__", version));
    }

    private static string LegacyVersion(string path, out string html)
    {
        html = File.ReadAllText(path).Replace("/* DESKTOP_PLUGIN_STYLES */", "")
            .Replace("<!-- DESKTOP_PLUGIN_NAV -->", "").Replace("<!-- DESKTOP_PLUGIN_MARKUP -->", "")
            .Replace("/* DESKTOP_PLUGIN_SCRIPT */", "");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(html));
        return Convert.ToHexStringLower(hash.AsSpan(0, 6));
    }

    private static void Measure(string label, Func<object> read)
    {
        for (int warm = 0; warm < 5; warm++) _ = read();
        var times = new double[100];
        long startBytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < times.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            GC.KeepAlive(read());
            times[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - startBytes;
        Array.Sort(times);
        Console.WriteLine($"{label}: {allocated / times.Length} B/request, p50 {times[49]:F2} us, p95 {times[94]:F2} us");
    }

    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
    }
}
