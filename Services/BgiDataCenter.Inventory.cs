using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.Services;

public static partial class BgiDataCenter
{
    internal sealed record InventoryItem(string Name, long? Count, long? Change = null);
    internal sealed record InventoryCategory(string Name, int Found, int Total, List<InventoryItem> Items);
    internal sealed record InventoryProfile(string Id, string Name);
    internal sealed record InventoryProfileSummary(string Id, string Name, bool HasRecords);
    internal sealed record InventoryRecord(string Id, string Name, DateTime ScannedAt, DateTime ModifiedAt);
    internal sealed record InventoryScan(string Id, string Name, DateTime ScannedAt, double DurationSeconds,
        IReadOnlyList<InventoryCategory> Categories);
    internal sealed record InventoryFollow(string Category, string Name);
    internal sealed record InventoryPoint(DateTime ScannedAt, long? Count);
    internal sealed record InventoryResult(bool Ok, string User, IReadOnlyList<InventoryProfile> Profiles,
        string? Profile, IReadOnlyList<InventoryRecord> Records, InventoryScan? Record,
        IReadOnlyList<InventoryFollow> Followed, string Retention, bool CanChangeRetention, string? ClearToken);
    internal sealed class InventoryFault(int status, string message) : Exception(message)
    {
        internal int Status => status;
    }

    private sealed record InventoryHeader(DateTime ScannedAt, double DurationSeconds);
    private readonly record struct InventorySourceStamp(DateTime ModifiedAt, long Bytes, long FileIndex, uint Volume);
    private sealed record InventoryFile(InventoryRecord Record, InventoryScan Scan, InventorySourceStamp? Source = null);
    private sealed record InventoryFolder(InventoryProfile Profile, InventoryFile[] Files, InventoryRecord[] Records,
        long ClearedThrough = 0);

    private const int InventoryFileLimit = 2 * 1024 * 1024;
    private const int InventoryArchiveLimit = 32 * 1024 * 1024;
    private const string InventoryScannerName = "BackpackScanner";
    private const string LegacyInventoryScannerName = "背包扫描";
    private const string InventoryArchiveName = "扫描结果历史记录.txt";
    private const int InventoryFollowLimit = 3000;
    private static readonly Lock InventoryFollowGate = new();
    private static readonly UTF8Encoding InventoryEncoding = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Regex InventoryTimeLine = new(
        @"^时间[：:]\s*(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\s+耗时[：:]\s*(\d+(?:\.\d+)?)\s*s$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex InventoryCategoryLine = new(
        @"^【([^】]+)】\s*(\d+)\s*/\s*(\d+)\s*种$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex InventoryItemLine = new(
        @"^(.+?)\s*×\s*(\d+|\d{1,3}(?:,\d{3})+|\?)$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex InventoryArchiveSeparator = new(
        @"^=====\s*第\s*\d+\s*次\s*·\s*\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\s*·\s*耗时\s*\d+(?:\.\d+)?\s*s\s*=====$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // Optional, read-only feeds. The absence of a provider leaves the scan code path unchanged.
    internal sealed record InventoryFeed(int Version, string AccountId, InventoryProfile Profile, bool IsDefault,
        InventoryScan[] Scans);
    internal sealed record InventoryReader(string Account, Func<InventoryFeed?> Read, Action EnsureCurrent);
    static partial void ResolveInventoryReader(string user, ref InventoryReader? reader);

    private static InventoryReader? ReaderFor(string user)
    {
        InventoryReader? reader = null;
        ResolveInventoryReader(user, ref reader);
        return reader;
    }

    private static bool IsInventoryArchiveProfile(string? profile) =>
        profile is { Length: 17 or 18 } && profile.StartsWith("archive:", StringComparison.Ordinal) &&
        profile.AsSpan("archive:".Length).IndexOfAnyExceptInRange('0', '9') < 0;

    private static async Task<InventoryProfileSummary[]> OptionalScanProfilesAsync(string user)
    {
        try { return await GetScanProfilesAsync(user).ConfigureAwait(false); }
        catch (InventoryFault ex) when (ex.Status == 409) { return []; }
    }

    internal static async Task<InventoryProfileSummary[]> GetInventoryProfilesAsync(string user)
    {
        var reader = ReaderFor(user);
        if (reader == null || await Task.Run(reader.Read).ConfigureAwait(false) is not { } feed)
            return await GetScanProfilesAsync(user).ConfigureAwait(false);
        var source = await OptionalScanProfilesAsync(user).ConfigureAwait(false);
        reader.EnsureCurrent();
        var item = new InventoryProfileSummary(feed.Profile.Id, feed.Profile.Name, true);
        return feed.IsDefault ? [item, .. source] : [.. source, item];
    }

    internal static async Task<InventoryResult> GetInventoryAsync(string user, string? profile, string? record)
    {
        var reader = ReaderFor(user);
        InventoryFeed? feed = null;
        if (reader != null)
        {
            try { feed = await Task.Run(reader.Read).ConfigureAwait(false); }
            catch (InventoryFault ex) when (ex.Status == 503 && profile != null && !profile.Contains(':'))
            {
                // An unreadable optional feed cannot prevent an explicit local scan request.
                reader.EnsureCurrent();
            }
        }
        if (profile?.Contains(':') == true && profile != feed?.Profile.Id)
            throw new InventoryFault(404, "档案来源不可用");
        if (reader == null || feed == null)
            return await GetScanInventoryAsync(user, profile, record).ConfigureAwait(false);

        bool requested = profile == feed.Profile.Id ||
            (profile == null && (record != null ? feed.Scans.Any(s => s.Id == record) : feed.IsDefault));
        if (!requested)
        {
            InventoryResult? original;
            try { original = await GetScanInventoryAsync(user, profile, record).ConfigureAwait(false); }
            catch (InventoryFault ex) when (ex.Status == 409 && profile == null && record == null)
            { original = null; }
            reader.EnsureCurrent();
            if (original != null && (original.Profile != null || profile != null || record != null))
                return original with { Profiles = feed.IsDefault
                    ? [feed.Profile, .. original.Profiles] : [.. original.Profiles, feed.Profile] };
        }
        var selected = record == null ? feed.Scans[0] : feed.Scans.FirstOrDefault(s => s.Id == record)
            ?? throw new InventoryFault(404, "本档案中未找到此记录");
        var available = (await OptionalScanProfilesAsync(user).ConfigureAwait(false))
            .Select(p => new InventoryProfile(p.Id, p.Name));
        var result = new InventoryResult(true, reader.Account,
            feed.IsDefault ? [feed.Profile, .. available] : [.. available, feed.Profile], feed.Profile.Id,
            feed.Scans.Select(s => new InventoryRecord(s.Id, s.Name, s.ScannedAt, s.ScannedAt)).ToArray(),
            selected, ReadInventoryFollows(reader.Account), DefaultInventoryRetention, false, null);
        reader.EnsureCurrent();
        return result;
    }


    private static async Task<InventoryProfileSummary[]> GetScanProfilesAsync(string user)
    {
        var (account, root) = FindInventoryRoot(user);
        var folders = await ReadInventorySnapshotAsync(account, root).ConfigureAwait(false);
        RequireCurrentInventoryRoot(account, root);
        // 使用同一份已发布的索引。最新一条始终可见，无需读取物品详情或生成清理令牌。
        return folders.Select(f => new InventoryProfileSummary(f.Profile.Id, f.Profile.Name, f.Records.Length > 0)).ToArray();
    }

    private static async Task<InventoryResult> GetScanInventoryAsync(string user, string? profile, string? record)
    {
        var (account, root) = FindInventoryRoot(user);
        var folders = await ReadInventorySnapshotAsync(account, root).ConfigureAwait(false);
        RequireCurrentInventoryRoot(account, root);
        var current = profile != null
            ? folders.FirstOrDefault(folder => string.Equals(folder.Profile.Id, profile, StringComparison.OrdinalIgnoreCase))
            : record == null ? folders.FirstOrDefault()
            : folders.FirstOrDefault(folder => folder.Records.Any(entry => entry.Id == record));
        if (profile != null && current == null) throw new InventoryFault(404, "未找到此扫描目录");
        var scope = current == null ? new InventoryRetentionState(DefaultInventoryRetention, 0, false)
            : ReadInventoryRetention(account, root, current.Profile.Id);
        long cutoff = scope.NormalCutoff(DateTime.Now);
        var latest = current?.Records.FirstOrDefault();
        var visible = current?.Records.Where(item => item.Id == latest?.Id || item.ScannedAt.Ticks >= cutoff)
            .ToArray() ?? [];
        var entry = record == null ? latest : visible.FirstOrDefault(item => item.Id == record);
        InventoryFile? selected = null;
        if (current != null && entry != null)
        {
            selected = current.Files.FirstOrDefault(file => file.Record.Id == entry.Id)
                ?? ReadSavedInventoryRecord(account, root, current.Profile.Id, entry);
        }
        if (record != null && selected == null)
            throw new InventoryFault(404, "未找到此背包扫描记录");
        RequireCurrentInventoryRoot(account, root);
        string? clearToken = current != null && visible.Length > 0
            ? InventoryClearToken(account, InventoryBinding(root), current.Profile.Id, current.ClearedThrough) : null;
        return new(true, account, folders.Select(folder => folder.Profile).ToArray(), current?.Profile.Id,
            visible, selected?.Scan, ReadInventoryFollows(account), scope.Period, CanChangeRetention: current != null, clearToken);
    }

    internal static async Task<IReadOnlyList<InventoryFollow>> SetInventoryFollowAsync(string user, string category, string name, bool followed)
    {
        if (!ValidInventoryToken(category, 120) || !ValidInventoryToken(name, 160))
            throw new InventoryFault(400, "须提供有效的物品和分类");
        var reader = ReaderFor(user);
        InventoryFeed? feed = reader == null ? null : await Task.Run(reader.Read).ConfigureAwait(false);
        bool inFeed = feed != null && (!followed || feed.Scans.Any(s => s.Categories
            .Any(c => c.Name == category && c.Items.Any(v => v.Name == name))));
        var (account, root) = inFeed ? (reader!.Account, "") : FindInventoryRoot(user);
        var item = new InventoryFollow(category, name);
        if (followed && !inFeed)
        {
            var folders = await ReadInventorySnapshotAsync(account, root).ConfigureAwait(false);
            if (!folders.Any(folder => folder.Files.Any(file => file.Scan.Categories
                    .Any(group => group.Name == category && group.Items.Any(entry => entry.Name == name)))) &&
                !HasSavedInventoryItem(account, root, folders, category, name))
                throw new InventoryFault(404, "该账号的扫描记录中没有此物品");
        }
        lock (InventoryFollowGate)
        {
            var data = LoadInventoryFollows();
            if (inFeed) reader!.EnsureCurrent();
            else RequireCurrentInventoryRoot(account, root);
            if (!data.TryGetValue(account, out var list)) list = [];
            bool changed;
            if (followed)
            {
                changed = !list.Contains(item);
                if (changed)
                {
                    if (list.Count >= InventoryFollowLimit) throw new InventoryFault(409, "关注列表已满");
                    list.Add(item);
                }
            }
            else changed = list.Remove(item);
            if (changed)
            {
                if (list.Count == 0) data.Remove(account);
                else data[account] = list;
                SaveInventoryFollows(data);
            }
            return list.ToArray();
        }
    }

    internal static IReadOnlyList<InventoryPoint> GetInventoryHistory(string user, string profile, string category, string name)
    {
        if (!ValidInventoryToken(profile, 255) || !ValidInventoryToken(category, 120) || !ValidInventoryToken(name, 160))
            throw new InventoryFault(400, "须指定扫描目录、分类和物品");
        if (profile.Contains(':'))
        {
            if (!IsInventoryArchiveProfile(profile)) throw new InventoryFault(404, "档案来源不可用");
            var reader = ReaderFor(user);
            var feed = reader?.Read();
            if (feed == null || feed.Profile.Id != profile) throw new InventoryFault(404, "档案来源不可用");
            var history = feed.Scans.Reverse().Select(s => new InventoryPoint(s.ScannedAt,
                s.Categories.FirstOrDefault(c => c.Name == category)?.Items.FirstOrDefault(v => v.Name == name)?.Count)).ToArray();
            reader!.EnsureCurrent();
            return history;
        }
        var (account, root) = FindInventoryRoot(user);
        var points = ReadInventoryHistory(account, root, profile, category, name);
        RequireCurrentInventoryRoot(account, root);
        return points;
    }

    internal static bool ValidInventoryToken(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && value == value.Trim() && !value.Any(char.IsControl);

    private static void RequireCurrentInventoryRoot(string account, string root)
    {
        var (_, current) = FindInventoryRoot(account);
        if (!SameInventoryRoot(current, root)) throw new InventoryFault(409, "账号绑定已更改，请稍后重试");
    }

    private static (string Account, string Root) FindInventoryRoot(string user)
    {
        if (string.IsNullOrWhiteSpace(user) || user.Length > 128 || user != user.Trim() || user.Any(char.IsControl))
            throw new InventoryFault(400, "须指定有效账号");
        var config = App.Config;
        var accounts = AccountScope.Accounts(config).Where(account =>
            string.Equals(account.UserName, user, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (accounts.Length != 1) throw new InventoryFault(404, "账号未配置或不在管理范围内");
        string accountName = accounts[0].UserName;
        string? exe = BgiPathResolver.GetBoundPath(accountName);
        if (string.IsNullOrEmpty(exe) || !Path.IsPathFullyQualified(exe) || exe.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InventoryFault(409, "请先绑定该账号的本机 BGI 路径");
        string? root = Path.GetDirectoryName(Path.GetFullPath(exe));
        if (root == null || new DriveInfo(Path.GetPathRoot(root)!).DriveType != DriveType.Fixed ||
            BgiPathResolver.HasSharedBoundDirectory(accountName, exe))
            throw new InventoryFault(409, "无法确认该账号独立的本机 BGI 目录");
        return (accountName, root);
    }

    private static InventoryFolder[] DiscoverInventory(string directory, CancellationToken ct)
    {
        if (!Directory.Exists(directory)) return [];
        RequireInventoryDirectory(directory);
        var options = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint };
        return new DirectoryInfo(directory).EnumerateDirectories("*", options)
            .Select(folder => ReadInventoryFolder(folder, ct))
            .ToArray();
    }

    private static void RequireInventoryDirectory(string path)
    {
        string root = Path.GetPathRoot(path)!;
        string current = root;
        foreach (string component in path[root.Length..].Split(Path.DirectorySeparatorChar,
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, component);
            var attrs = File.GetAttributes(current);
            if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new InventoryFault(409, "扫描目录不在该账号绑定的本机路径内");
        }
    }

    private static InventoryFolder ReadInventoryFolder(DirectoryInfo folder, CancellationToken ct)
    {
        RequireInventoryDirectory(folder.FullName);
        var sources = new List<InventoryFile>();
        var options = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in folder.EnumerateFiles("扫描结果*.txt", options))
        {
            ct.ThrowIfCancellationRequested();
            if (IsInventoryScanName(file.Name) && ReadInventoryFile(folder.Name, file.FullName) is { } source)
                sources.Add(source);
        }
        return new(new(folder.Name, folder.Name), SortInventoryFiles(sources), []);
    }

    private static bool IsInventoryScanName(string name) => name.StartsWith("扫描结果", StringComparison.Ordinal)
        && !name.Equals(InventoryArchiveName, StringComparison.OrdinalIgnoreCase)
        && Path.GetExtension(name).Equals(".txt", StringComparison.OrdinalIgnoreCase);

    private static InventoryFile[] SortInventoryFiles(IEnumerable<InventoryFile> sources) =>
        sources.OrderByDescending(file => file.Record.ScannedAt)
            .ThenByDescending(file => file.Record.ModifiedAt)
            .ThenBy(file => file.Record.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    private static InventoryFile? ReadInventoryFile(string profile, string path)
    {
        try
        {
            using var stream = OpenInventoryFile(path, out var source);
            if (stream == null) return null;
            string name = Path.GetFileName(path);
            using var reader = new StreamReader(stream, InventoryEncoding, detectEncodingFromByteOrderMarks: false);
            return ParseInventory(reader, GetInventoryRecordId(profile, name), name) is { } scan
                ? new(new(scan.Id, name, scan.ScannedAt, source.ModifiedAt), scan, source) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException) { return null; }
    }

    private static string GetInventoryRecordId(string profile, string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile + "\n" + key)).AsSpan(0, 16)).ToLowerInvariant();

    private static string GetSavedInventoryRecordId(string profile, DateTime scannedAt) =>
        GetInventoryRecordId(profile, "\n" + scannedAt.Ticks.ToString(CultureInfo.InvariantCulture));

    private static IEnumerable<InventoryFile> ReadInventoryArchive(TextReader reader, string profile, CancellationToken ct)
    {
        var block = new StringBuilder();
        bool hasSeparator = false;
        for (string? line = reader.ReadLine(); line != null; line = reader.ReadLine())
        {
            ct.ThrowIfCancellationRequested();
            if (InventoryArchiveSeparator.IsMatch(line.TrimStart('\uFEFF').Trim()))
            {
                if (ParseInventoryArchiveBlock(block, profile) is { } previous) yield return previous;
                block.Clear();
                hasSeparator = true;
            }
            else if (hasSeparator && block.Length <= InventoryFileLimit)
            {
                block.AppendLine(line);
            }
        }
        if (ParseInventoryArchiveBlock(block, profile) is { } last) yield return last;
    }

    private static InventoryFile? ParseInventoryArchiveBlock(StringBuilder block, string profile)
    {
        if (block.Length is 0 or > InventoryFileLimit) return null;
        using var reader = new StringReader(block.ToString().TrimStart());
        if (ParseInventory(reader, "", InventoryArchiveName) is not { } scan) return null;
        string id = GetSavedInventoryRecordId(profile, scan.ScannedAt);
        return new(new(id, InventoryArchiveName, scan.ScannedAt, DateTime.MinValue), scan with { Id = id });
    }

    internal static InventoryScan? ParseInventory(TextReader reader, string id, string name)
    {
        var header = ReadInventoryHeader(reader);
        if (header == null) return null;
        var categories = new List<InventoryCategory>();
        InventoryCategory? current = null;
        for (string? row = reader.ReadLine(); row != null; row = reader.ReadLine())
        {
            string line = row.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('【'))
            {
                var category = InventoryCategoryLine.Match(line);
                // 扫描脚本在首个分类前列出识别诊断，里面的“×2”是重复次数。
                if (current == null && !category.Success &&
                    (line.StartsWith("【异常重复】", StringComparison.Ordinal) ||
                     line.StartsWith("【问题】", StringComparison.Ordinal)))
                    continue;
                if (!category.Success ||
                    !int.TryParse(category.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int found) ||
                    !int.TryParse(category.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int total) ||
                    found > total)
                    return null;
                current = new(category.Groups[1].Value, found, total, []);
                categories.Add(current);
            }
            else if (current != null)
            {
                var item = InventoryItemLine.Match(line);
                if (!item.Success) return null;
                string quantity = item.Groups[2].Value;
                long? count = null;
                if (quantity != "?")
                {
                    if (!long.TryParse(quantity, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out long parsed))
                        return null;
                    count = parsed;
                }
                current.Items.Add(new(item.Groups[1].Value.Trim(), count));
            }
        }
        if (categories.Count == 0 || categories.Any(group => group.Items.Count < group.Found || group.Items.Count > group.Total))
            return null;
        return new(id, name, header.ScannedAt, header.DurationSeconds, categories);
    }

    private static InventoryHeader? ReadInventoryHeader(TextReader reader)
    {
        if (reader.ReadLine()?.TrimStart('\uFEFF').Trim() != "背包扫描结果") return null;
        for (int line = 0; line < 4; line++)
        {
            string? entry = reader.ReadLine();
            if (entry == null) return null;
            var heading = InventoryTimeLine.Match(entry.Trim());
            if (heading.Success && DateTime.TryParseExact(heading.Groups[1].Value, "yyyy-MM-dd HH:mm:ss",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp) &&
                double.TryParse(heading.Groups[2].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture,
                    out double duration) && double.IsFinite(duration))
                return new(timestamp, duration);
        }
        return null;
    }

    private static FileStream? OpenInventoryFile(string path, out InventorySourceStamp source, int limit = InventoryFileLimit,
        FileShare share = FileShare.Read | FileShare.Delete, bool allowEmpty = false)
    {
        source = default;
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, share,
            4096, FileOptions.SequentialScan);
        try
        {
            var finalPath = new StringBuilder(Math.Max(path.Length + 8, 512));
            uint chars = GetFinalPathNameByHandleW(stream.SafeFileHandle, finalPath, (uint)finalPath.Capacity, 0);
            if (chars == 0 || chars >= finalPath.Capacity ||
                !string.Equals(finalPath.ToString(), @"\\?\" + path, StringComparison.OrdinalIgnoreCase) ||
                !GetFileInformationByHandle(stream.SafeFileHandle, out var info) || info.Links != 1 ||
                (info.Attributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                stream.Dispose();
                return null;
            }
            long length = ((long)info.SizeHigh << 32) | info.SizeLow;
            if ((!allowEmpty && length == 0) || length < 0 || length > limit)
            {
                stream.Dispose();
                return null;
            }
            source = new(DateTime.FromFileTimeUtc(((long)info.WriteHigh << 32) | info.WriteLow), length,
                ((long)info.IndexHigh << 32) | info.IndexLow, info.Volume);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static string InventoryFollowsPath => Path.Combine(AppIdentity.DataDir, "bgi-inventory-follows.json");

    private static IReadOnlyList<InventoryFollow> ReadInventoryFollows(string user)
    {
        lock (InventoryFollowGate) return LoadInventoryFollows().TryGetValue(user, out var items) ? items.ToArray() : [];
    }

    private static Dictionary<string, List<InventoryFollow>> LoadInventoryFollows()
    {
        if (!File.Exists(InventoryFollowsPath)) return new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var input = File.OpenRead(InventoryFollowsPath);
            var data = JsonSerializer.Deserialize<Dictionary<string, List<InventoryFollow>>>(input);
            return data == null ? new(StringComparer.OrdinalIgnoreCase) : new(data, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            throw new InventoryFault(503, "无法读取背包关注记录");
        }
    }

    private static void SaveInventoryFollows(Dictionary<string, List<InventoryFollow>> data)
    {
        string path = InventoryFollowsPath;
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, data);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InventoryFault(503, "无法保存背包关注记录");
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InventoryFileInformation
    {
        internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out InventoryFileInformation info);
}
