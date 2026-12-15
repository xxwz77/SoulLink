using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services
{
    public static partial class CloudUpdater
    {
        private const string Repository = "xxwz77/SoulLink";
        private const string ManualAgentDirectory = "手动代理";
        private static readonly HttpClient GitHub = CreateGitHubClient();

        public sealed class Manifest
        {
            public string Version { get; init; } = "";
            public string Notes { get; init; } = "";
            internal Asset Core { get; init; } = null!;
            internal Asset Agent { get; init; } = null!;
            internal Asset Broker { get; init; } = null!;
            internal Uri? UpdateEndpoint { get; init; }
            internal bool UsesExperimentalFeed { get; init; }
            internal bool IsExperimental => System.Version.Parse(Version).Build > 0;
        }

        internal sealed record Asset(string Name, Version Version, string Hash, long Size);

        private sealed class Release
        {
            [JsonPropertyName("tag_name")] public string? Tag { get; init; }
            [JsonPropertyName("body")] public string? Notes { get; init; }
            [JsonPropertyName("draft")] public bool Draft { get; init; }
            [JsonPropertyName("prerelease")] public bool Prerelease { get; init; }
            [JsonPropertyName("assets")] public ReleaseAsset[]? Assets { get; init; }
        }

        private sealed class ReleaseAsset
        {
            [JsonPropertyName("name")] public string? Name { get; init; }
            [JsonPropertyName("state")] public string? State { get; init; }
            [JsonPropertyName("digest")] public string? Digest { get; init; }
            [JsonPropertyName("size")] public long Size { get; init; }
        }

        public static string CurrentVersion => typeof(CloudUpdater).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        internal static bool IsDevelopmentBuild => Environment.GetEnvironmentVariable("SOULLINK_DEV_BUILD") == "1"
            || File.Exists(Path.Combine(AppContext.BaseDirectory, ".soullink-dev"));
        internal static bool IncludesExperimentalUpdates => !IsDevelopmentBuild && ExperimentalModule.Enabled;
        internal static bool IsNewer(Manifest manifest) => Version.Parse(manifest.Version) > Version.Parse(CurrentVersion);
        internal static bool IsEligible(Manifest manifest, bool includeExperimental) => includeExperimental || !manifest.IsExperimental;
        internal static bool CanInstall(Manifest manifest) => !IsDevelopmentBuild && IsNewer(manifest) &&
            IsEligible(manifest, IncludesExperimentalUpdates);

        public static async Task<Manifest?> CheckAsync(CancellationToken ct = default)
        {
            try
            {
                return await FetchUpdateAsync(ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { return null; }
        }

        internal static async Task<Manifest?> FetchUpdateAsync(CancellationToken ct = default)
        {
            var release = await FetchLatestReleaseAsync(ct).ConfigureAwait(false);
            return release != null && IsNewer(release) && IsEligible(release, IncludesExperimentalUpdates) ? release : null;
        }

        internal static Task<Manifest?> FetchLatestReleaseAsync(CancellationToken ct = default)
            => FetchLatestReleaseAsync(ConfiguredUpdateEndpoint, IncludesExperimentalUpdates, ct);

        internal static async Task<Manifest?> FetchLatestReleaseAsync(Uri? endpoint, bool includeExperimental, CancellationToken ct)
        {
            var stable = FetchStableReleaseAsync(endpoint, ct);
            if (!includeExperimental || endpoint == null)
                return SelectLatest(await stable.ConfigureAwait(false), null, includeExperimental);

            var experimental = await FetchOptionalExperimentalReleaseAsync(endpoint, ct).ConfigureAwait(false);
            try { return SelectLatest(await stable.ConfigureAwait(false), experimental, includeExperimental); }
            catch (Exception error) when (experimental != null && !ct.IsCancellationRequested &&
                (error is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException))
            {
                return experimental;
            }
        }

        internal static Manifest? SelectLatest(Manifest? stable, Manifest? experimental, bool includeExperimental)
        {
            if (stable != null && !IsEligible(stable, includeExperimental)) stable = null;
            if (!includeExperimental || experimental == null) return stable;
            return stable == null || Version.Parse(experimental.Version) > Version.Parse(stable.Version) ? experimental : stable;
        }

        private static async Task<Manifest?> FetchStableReleaseAsync(Uri? endpoint, CancellationToken ct)
        {
            if (endpoint != null)
            {
                try { return await FetchServerReleaseAsync(endpoint, experimental: false, ct).ConfigureAwait(false); }
                catch (HttpRequestException error) when (!ct.IsCancellationRequested &&
                    (error.StatusCode is null or HttpStatusCode.NotFound || (int?)error.StatusCode >= 500)) { }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
            return GetUpdate(await FetchGitHubReleaseAsync(ct).ConfigureAwait(false), null);
        }

        private static HttpClient CreateGitHubClient()
        {
            var client = new HttpClient(new SocketsHttpHandler { UseCookies = false })
            {
                Timeout = TimeSpan.FromSeconds(20)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("SoulLink-Updater");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return client;
        }

        private static async Task<Release?> FetchGitHubReleaseAsync(CancellationToken ct)
        {
            using var response = await GitHub.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest",
                HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await JsonSerializer.DeserializeAsync<Release>(stream, cancellationToken: ct).ConfigureAwait(false);
        }

        internal static Manifest? ParseRelease(string json, Version local)
            => GetUpdate(JsonSerializer.Deserialize<Release>(json), local);

        private static Manifest? GetUpdate(Release? release, Version? local)
        {
            if (release is null || release.Draft || release.Prerelease || release.Tag is not { } tag
                || !tag.StartsWith('v') || !TryVersion(tag[1..], out var remote) || local != null && remote <= local)
                return null;

            var core = FindAsset(release, "update-", remote);
            var agent = FindAsset(release, "agent-");
            var broker = FindAsset(release, "broker-");
            if (core == null || agent == null || broker == null)
                throw new InvalidDataException("发布包缺少必要的组件或校验信息。");

            return new Manifest { Version = remote.ToString(3), Notes = release.Notes ?? "", Core = core, Agent = agent, Broker = broker };
        }

        private static Asset? FindAsset(Release release, string prefix, Version? required = null)
        {
            Asset? match = null;
            foreach (var item in release.Assets ?? Array.Empty<ReleaseAsset>())
            {
                string? name = item.Name;
                if (name == null || !name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(".zip", StringComparison.Ordinal)
                    || !TryVersion(name[prefix.Length..^4], out var version) || (required != null && version != required))
                    continue;
                string? digest = item.Digest;
                if (match != null || item.State != "uploaded" || item.Size <= 0 || digest == null || digest.Length != 71
                    || !digest.StartsWith("sha256:", StringComparison.Ordinal) || !digest[7..].All(Uri.IsHexDigit))
                    return null;
                match = new Asset(name, version, digest[7..], item.Size);
            }
            return match;
        }

        private static bool TryVersion(string text, out Version version)
        {
            version = new Version(0, 0, 0);
            if (!Version.TryParse(text, out var parsed) || parsed.Build < 0 || parsed.Revision >= 0 || parsed.ToString(3) != text)
                return false;
            version = parsed;
            return true;
        }

        internal static bool NeedsComponent(string directory, string exeName, Version offered)
            => EngineComponentVersions.NeedsUpdate(Path.Combine(directory, exeName), exeName, offered);

        internal static Uri DownloadAddress(Manifest manifest, Asset asset) => manifest.UpdateEndpoint is { } origin
            ? new Uri(origin, $"{ServerFeedPath(manifest.UsesExperimentalFeed)}/files/{manifest.Version}/{asset.Name}")
            : new Uri($"https://github.com/{Repository}/releases/download/v{manifest.Version}/{asset.Name}");

        internal static string? StartInstaller(string package, Manifest manifest, bool loginUpdate = false)
        {
            if (IsDevelopmentBuild) return "DEV 版由开发构建更新。";
            if (!CanInstall(manifest)) return "此版本已不符合当前更新设置，请重新检查。";
            string? self = Environment.ProcessPath;
            if (string.IsNullOrEmpty(self)) return "无法定位当前程序，请手动下载更新。";
            string directory = Path.GetDirectoryName(self) ?? "";
            string updater = Path.Combine(directory, "SoulLink.Updater.exe");
            if (!File.Exists(updater)) return "更新组件缺失，请重新安装完整版本。";

            try
            {
                var start = new ProcessStartInfo(updater)
                {
                    UseShellExecute = false,
                    WorkingDirectory = directory
                };
                start.ArgumentList.Add("--pid");
                start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                start.ArgumentList.Add("--root");
                start.ArgumentList.Add(directory);
                start.ArgumentList.Add("--exe");
                start.ArgumentList.Add(Path.GetFileName(self));
                start.ArgumentList.Add("--package");
                start.ArgumentList.Add(package);

                var parsed = CommandLine.Parse(App.StartArgs);
                var uiArguments = new List<string> { "--identity=" + AppIdentity.Name };
                if (loginUpdate)
                {
                    start.ArgumentList.Add("--quiet");
                    start.ArgumentList.Add("--login-update");
                    uiArguments.Add("--autostart-resume");
                }
                if (parsed.WantsQuiet) uiArguments.Add("--quiet");
                foreach (string option in new[] { "page", "show", "verbose-log" })
                    if (parsed.Options.TryGetValue(option, out string? value))
                        uiArguments.Add("--" + option + "=" + value);
                UpdateRestartContext.Set(start, AppIdentity.DataDir, ConfigStore.ConfigPath, uiArguments);

                if (!CanInstall(manifest)) return "此版本已不符合当前更新设置，请重新检查。";
                using var process = Process.Start(start);
                if (process != null) return null;
            }
            catch { }
            return "无法启动更新程序，请稍后重试。";
        }

        internal static void RemoveDownloadedPackage(string? package)
        {
            if (package == null) return;
            try
            {
                File.Delete(package);
                var directory = Path.GetDirectoryName(package);
                if (directory != null && !Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public static async Task<string> DownloadAsync(Manifest manifest, IProgress<double>? progress, CancellationToken ct = default)
        {
            if (!CanInstall(manifest)) throw new InvalidOperationException("此版本已不符合当前更新设置，请重新检查。");
            var assets = new List<Asset> { manifest.Core };
            string installDir = AppContext.BaseDirectory;
            bool updateRootAgent = NeedsComponent(installDir, EngineComponentVersions.AgentFile, manifest.Agent.Version);
            bool updateManualAgent = NeedsComponent(Path.Combine(installDir, ManualAgentDirectory),
                EngineComponentVersions.AgentFile, manifest.Agent.Version);
            if (updateRootAgent || updateManualAgent) assets.Add(manifest.Agent);
            if (NeedsComponent(installDir, EngineComponentVersions.BrokerFile, manifest.Broker.Version)) assets.Add(manifest.Broker);

            var directory = Directory.CreateTempSubdirectory("SoulLinkUpdate-");
            try
            {
                long expected = assets.Sum(a => a.Size);
                long done = 0;
                foreach (var asset in assets)
                {
                    long alreadyDownloaded = done;
                    await DownloadAssetAsync(manifest, asset, directory.FullName,
                        n => progress?.Report((double)(alreadyDownloaded + n) / expected), ct).ConfigureAwait(false);
                    done += asset.Size;
                }

                string package = Path.Combine(directory.FullName, manifest.Core.Name);
                if (assets.Count > 1)
                {
                    // The existing standalone updater accepts a single ZIP.
                    string combined = Path.Combine(directory.FullName, "combined.zip");
                    await MergeAsync(combined, directory.FullName, assets, IncludeEntry, ct).ConfigureAwait(false);
                    foreach (var asset in assets) File.Delete(Path.Combine(directory.FullName, asset.Name));
                    File.Move(combined, package);
                }
                if (!CanInstall(manifest)) throw new InvalidOperationException("此版本已不符合当前更新设置，请重新检查。");
                return package;
            }
            catch
            {
                try { directory.Delete(recursive: true); } catch { }
                throw;
            }

            bool IncludeEntry(Asset asset, string path) => asset != manifest.Agent
                || (path.StartsWith(ManualAgentDirectory + "/", StringComparison.OrdinalIgnoreCase) ? updateManualAgent : updateRootAgent);
        }

        private static async Task DownloadAssetAsync(Manifest manifest, Asset asset, string directory, Action<long> received, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            var client = manifest.UpdateEndpoint == null ? GitHub : UpdateServer;
            using var response = await client.GetAsync(DownloadAddress(manifest, asset),
                HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long lengthOnWire && lengthOnWire != asset.Size)
                throw new InvalidDataException("下载的文件校验不通过。");
            using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var output = File.Create(Path.Combine(directory, asset.Name));
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            long count = 0;
            int length;
            while ((length = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) != 0)
            {
                count += length;
                if (count > asset.Size) throw new InvalidDataException("下载的文件校验不通过。");
                await output.WriteAsync(buffer.AsMemory(0, length), timeout.Token).ConfigureAwait(false);
                hash.AppendData(buffer, 0, length);
                received(count);
            }
            if (count != asset.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(asset.Hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("下载的文件校验不通过。");
        }

        private static async Task MergeAsync(string target, string directory, List<Asset> assets,
            Func<Asset, string, bool> includeEntry, CancellationToken ct)
        {
            using var output = ZipFile.Open(target, ZipArchiveMode.Create);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var asset in assets)
            {
                using var input = ZipFile.OpenRead(Path.Combine(directory, asset.Name));
                foreach (var entry in input.Entries)
                {
                    if (entry.Name.Length == 0) continue;
                    string name = entry.FullName.Replace('\\', '/');
                    if (!includeEntry(asset, name)) continue;
                    if (!names.Add(name)) throw new InvalidDataException("发布包包含重复文件。");
                    using var source = entry.Open();
                    using var destination = output.CreateEntry(name, CompressionLevel.Fastest).Open();
                    await source.CopyToAsync(destination, ct).ConfigureAwait(false);
                }
            }
        }
    }
}
