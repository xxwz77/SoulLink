using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.RemoteProtocol;

namespace SoulLink.Services;

internal static class SessionTrustHost
{
    internal sealed record Scope(string Target, int SessionId, string Binding, string Access, bool AllowLogs);
    internal sealed record Target(string Id, string Label, string User, int SessionId, string Binding);
    private sealed record Candidate(string Id, string Label, string User, string Login, int Session);

    internal static Target[] Roster()
    {
        if (!BgiTrust.Enabled) return [];
        var candidates = Application.Current.Dispatcher.Invoke(() =>
        {
            var rows = AccountScope.Accounts().Where(account =>
                    RdpSessionOperation.UsesLocalSession(account.RdpHost, AccountScope.IsLanAgentPaired(account)) &&
                    !AccountScope.IsPrimaryUser(account))
                .Select(account => new Candidate(account.Id, account.Caption, account.UserName, account.EffectiveRdpUserName,
                    AccountStateCenter.Get(account.Id)?.SessionId ?? 0)).ToList();
            if (PrimarySessionRemote.GetTarget() is { } primary)
                rows.Add(new(primary.AccountId, "主会话", primary.UserName, primary.UserName, primary.SessionId));
            return rows.ToArray();
        });

        return candidates.Select(row =>
        {
            string? owner = RdpSessionOperation.ResolveOwner(row.User);
            if (owner == null || RdpSessionOperation.ResolveOwner(row.Login) != owner) return null;
            int session = row.Session > 0 && QuickActionPlan.MatchesSessionOwner(row.Session, owner) ? row.Session : 0;
            string binding = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.Id + "\n" + owner)))
                .ToLowerInvariant();
            return new Target(row.Id, string.IsNullOrWhiteSpace(row.Label) ? row.User : row.Label, row.User, session, binding);
        }).OfType<Target>().ToArray();
    }

    internal static Target? Resolve(Scope scope)
    {
        if (scope.Access is not ("view" or "full") || string.IsNullOrEmpty(scope.Target) || scope.Binding?.Length != 64)
            return null;
        return Roster().FirstOrDefault(row => row.Id == scope.Target && row.Binding == scope.Binding &&
            row.SessionId == scope.SessionId);
    }

    internal static bool Allows(Scope scope, Target target, RemoteFeatureRoute route, IReadOnlyDictionary<string, string> query)
    {
        bool Has(string key, string expected) => query.TryGetValue(key, out string? value)
            && string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
        return route.Kind switch
        {
            RemoteFeatureKind.Sessions => true,
            RemoteFeatureKind.Stream or RemoteFeatureKind.StreamDiagnostics or RemoteFeatureKind.StreamIdr =>
                target.SessionId > 0 && Has("sessionId", target.SessionId.ToString(CultureInfo.InvariantCulture)),
            RemoteFeatureKind.StreamInput => scope.Access == "full" && target.SessionId > 0 &&
                Has("sessionId", target.SessionId.ToString(CultureInfo.InvariantCulture)),
            RemoteFeatureKind.TaskRead or RemoteFeatureKind.TaskWrite => scope.Access == "full" && Has("account", target.User),
            RemoteFeatureKind.MainRead => route.Path switch
            {
                "/api/session-trust/workbench" or "/api/session-trust/workbench/item" => scope.Access == "full",
                "/api/bgi/runs" or "/api/bgi/runs/routes" or "/api/bgi/picks" or "/api/bgi/stats"
                    or "/api/bgi/inventory" or "/api/bgi/inventory/history" => scope.Access == "full" && Has("user", target.User),
                "/api/bgi/editor/status" => scope.Access == "full" && Has("account", target.User),
                "/api/updates/settings" or "/api/updates/status" => scope.Access == "full" && Has("accountId", target.Id),
                _ => false
            },
            RemoteFeatureKind.MainWrite => scope.Access == "full" && route.Path == "/api/session-trust/workbench/save",
            _ => false
        };
    }

    internal static async Task<FileStream?> CollectLogsAsync(Target target, DateTime day, CancellationToken ct)
    {
        if (day.Date > DateTime.Today) return null;
        var bgi = await Application.Current.Dispatcher.InvokeAsync(() => MobileUpdateService.TrustedBgiTarget(target.Id));
        string[] bgiFiles = [];
        if (bgi is { } source)
        {
            string expected = BgiDailyLogProbe.ExpectedPath(source.Path, day);
            string? folder = Path.GetDirectoryName(expected);
            if (folder != null && Directory.Exists(folder))
                bgiFiles = Directory.EnumerateFiles(folder, LanBgiLogName.SearchPattern)
                    .Where(file => LanBgiLogName.TryParse(Path.GetFileName(file), out var date, out _) && date == day)
                    .Take(128).ToArray();
        }

        var agent = WebServer.FindRemoteAgent(target.SessionId);
        DateTimeOffset? started = null;
        string[] agentLogs = [];
        if (agent is { } pinned && pinned.AccountId == target.Id && day >= DateTime.Today.AddDays(-6))
        {
            try
            {
                using var process = Process.GetProcessById(pinned.Pid);
                if (process.SessionId == target.SessionId)
                {
                    started = process.StartTime;
                    string suffix = $".session-{target.SessionId}-pid-{pinned.Pid}.log";
                    string folder = Path.Combine(ApplicationLog.RootDirectory, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    if (Directory.Exists(folder))
                        agentLogs = Directory.EnumerateFiles(folder, "SoulLink.*.log*").Where(file =>
                        {
                            string leaf = Path.GetFileName(file);
                            return (leaf.StartsWith("SoulLink.agent-", StringComparison.Ordinal) ||
                                    leaf.StartsWith("SoulLink.windows-agent-", StringComparison.Ordinal)) &&
                                (leaf.EndsWith(suffix, StringComparison.Ordinal) || leaf.EndsWith(suffix + ".old", StringComparison.Ordinal));
                        }).Take(32).ToArray();
                }
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        if (bgiFiles.Length == 0 && agentLogs.Length == 0) return null;

        var output = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try
        {
            long raw = 0;
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                int number = 0;
                foreach (var file in bgiFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    using var input = BgiDataCenter.OpenTrustedLogFile(file, 32 * 1024 * 1024);
                    if (input == null) continue;
                    long size = input.Length;
                    if ((raw += size) > 64 * 1024 * 1024) throw new InvalidDataException();
                    await using var entry = archive.CreateEntry($"BGI/{++number:D3}-{Path.GetFileName(file)}",
                        CompressionLevel.Fastest).Open();
                    await BgiTrustLogs.CopySnapshotAsync(input, entry, size, ct).ConfigureAwait(false);
                }
                if (started is { } processStart)
                    foreach (var file in agentLogs)
                    {
                        using var input = BgiDataCenter.OpenTrustedLogFile(file, 6 * 1024 * 1024);
                        if (input == null) continue;
                        if ((raw += input.Length) > 64 * 1024 * 1024) throw new InvalidDataException();
                        using var reader = new StreamReader(input, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                        await using var writer = new StreamWriter(archive.CreateEntry("SoulLink/" + Path.GetFileName(file),
                            CompressionLevel.Fastest).Open(), Encoding.UTF8);
                        bool acceptedLine = false;
                        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                        {
                            if (line.Length >= 30 && DateTimeOffset.TryParseExact(line[..30], "yyyy-MM-dd HH:mm:ss.fff zzz",
                                CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
                                acceptedLine = at >= processStart.ToUniversalTime();
                            if (acceptedLine) await writer.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
                        }
                    }
            }
            if (output.Length is <= 0 or > BgiTrustLogs.MaxZip) throw new InvalidDataException();
            output.Position = 0;
            return output;
        }
        catch
        {
            await output.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

internal static partial class RemoteLink
{
    internal static async Task PublishSessionTrustAsync(Uri endpoint, string deviceId, string deviceToken, CancellationToken token)
    {
        var wake = Channel.CreateBounded<bool>(1);
        using var tick = TickHub.RegisterBackground("互联授权会话", 10, () => wake.Writer.TryWrite(true));
        wake.Writer.TryWrite(true);
        try
        {
            await foreach (bool _ in wake.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                var sessions = SessionTrustHost.Roster().Select(row => new { target = row.Id, row.Label, row.SessionId, row.Binding }).ToArray();
                using var request = CreateCloudRequest(endpoint, $"tunnel/{deviceId}/session-trust", HttpMethod.Post, deviceToken);
                request.Content = JsonContent.Create(new { sessions }, options: Json);
                try
                {
                    using var response = await Client.SendAsync(request, token).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.NotFound) return;
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
                {
                    if (token.IsCancellationRequested) return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
