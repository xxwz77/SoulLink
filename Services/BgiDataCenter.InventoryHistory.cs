using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace SoulLink.Services;

public static partial class BgiDataCenter
{
    private static readonly Lock InventoryHistoryGate = new();
    private const int InventoryArchiveParserVersion = 2;

    private static string InventoryHistoryPath => Path.Combine(AppIdentity.DataDir, "bgi-inventory.sqlite");

    private static string InventoryBinding(string root) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())));

    private static SqliteConnection OpenInventoryHistory()
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = InventoryHistoryPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 3,
            Pooling = false
        };
        var db = new SqliteConnection(cs.ToString());
        try
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                PRAGMA foreign_keys = ON;
                CREATE TABLE IF NOT EXISTS inventory_scans (
                    id INTEGER PRIMARY KEY,
                    account TEXT COLLATE NOCASE NOT NULL,
                    binding TEXT NOT NULL,
                    profile TEXT COLLATE NOCASE NOT NULL,
                    scanned_at INTEGER NOT NULL,
                    digest TEXT NOT NULL,
                    modified_at INTEGER NOT NULL,
                    UNIQUE (account, binding, profile, scanned_at)
                );
                CREATE TABLE IF NOT EXISTS inventory_items (
                    id INTEGER PRIMARY KEY,
                    category TEXT NOT NULL,
                    name TEXT NOT NULL,
                    UNIQUE (category, name)
                );
                CREATE TABLE IF NOT EXISTS inventory_counts (
                    scan INTEGER NOT NULL REFERENCES inventory_scans(id) ON DELETE CASCADE,
                    item INTEGER NOT NULL REFERENCES inventory_items(id),
                    quantity INTEGER NOT NULL,
                    PRIMARY KEY (scan, item)
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS inventory_unknown_counts (
                    scan INTEGER NOT NULL REFERENCES inventory_scans(id) ON DELETE CASCADE,
                    item INTEGER NOT NULL REFERENCES inventory_items(id),
                    PRIMARY KEY (scan, item)
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS inventory_snapshots (
                    scan INTEGER PRIMARY KEY REFERENCES inventory_scans(id) ON DELETE CASCADE,
                    name TEXT NOT NULL,
                    duration REAL NOT NULL,
                    categories BLOB NOT NULL
                );
                CREATE TABLE IF NOT EXISTS inventory_scan_sources (
                    scan INTEGER PRIMARY KEY REFERENCES inventory_scans(id) ON DELETE CASCADE,
                    name TEXT NOT NULL COLLATE NOCASE,
                    file_index INTEGER NOT NULL,
                    volume INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS inventory_archive_state (
                    account TEXT COLLATE NOCASE NOT NULL,
                    binding TEXT NOT NULL,
                    profile TEXT COLLATE NOCASE NOT NULL,
                    version INTEGER NOT NULL,
                    modified_at INTEGER NOT NULL,
                    bytes INTEGER NOT NULL,
                    file_index INTEGER NOT NULL,
                    volume INTEGER NOT NULL,
                    PRIMARY KEY (account, binding, profile)
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS inventory_clear_watermarks (
                    account TEXT COLLATE NOCASE NOT NULL,
                    binding TEXT NOT NULL,
                    profile TEXT COLLATE NOCASE NOT NULL,
                    cleared_through INTEGER NOT NULL,
                    PRIMARY KEY (account, binding, profile)
                ) WITHOUT ROWID;
                """ + InventoryRetentionSchema;
            cmd.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static string InventoryClearToken(string account, string binding, string profile, long clearedThrough) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"{account}\n{binding}\n{profile}\n{clearedThrough}"))));

    private static long ReadInventoryClearWatermark(SqliteConnection db, SqliteTransaction tx,
        string account, string binding, string profile)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT cleared_through FROM inventory_clear_watermarks
            WHERE account=$account AND binding=$binding AND profile=$profile;
            """;
        SetInventoryScope(cmd, account, binding, profile);
        return cmd.ExecuteScalar() is long clearedThrough ? clearedThrough : 0;
    }

    internal static async Task ClearInventoryScansAsync(string user, string profile, string token, bool confirmed)
    {
        if (!ValidInventoryToken(profile, 255) || token is not { Length: 64 } || !token.All(char.IsAsciiHexDigit))
            throw new InventoryFault(400, "背包清理字段无效");
        if (!confirmed) throw new InventoryFault(409, "请确认清空所选扫描档案的记录");
        var (account, root) = FindInventoryRoot(user);
        string binding = InventoryBinding(root);
        var subscription = GetInventorySubscription(account, root);
        await ReadInventorySnapshotAsync(subscription).ConfigureAwait(false);

        lock (InventoryHistoryGate)
        {
            RequireCurrentInventoryRoot(account, root);
            if (subscription.Snapshot.FirstOrDefault(folder =>
                string.Equals(folder.Profile.Id, profile, StringComparison.OrdinalIgnoreCase)) is not { } selected)
                throw new InventoryFault(404, "未找到此扫描目录");
            profile = selected.Profile.Id;
            using var db = OpenInventoryHistory();
            using var tx = db.BeginTransaction();
            long previousClear = ReadInventoryClearWatermark(db, tx, account, binding, profile);
            if (selected.Records.Length == 0 || token != InventoryClearToken(account, binding, profile, previousClear))
                throw new InventoryFault(409, "扫描档案已变更，请刷新后重试");
            long clearedThrough = Math.Max(DateTime.Now.Ticks, LatestInventoryScanAt(db, tx, account, binding, profile));

            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO inventory_clear_watermarks(account,binding,profile,cleared_through)
                VALUES($account,$binding,$profile,$cutoff)
                ON CONFLICT(account,binding,profile) DO UPDATE SET cleared_through=excluded.cleared_through;
                DELETE FROM inventory_protected_counts WHERE account=$account AND binding=$binding AND profile=$profile;
                DELETE FROM inventory_changes WHERE account=$account AND binding=$binding AND profile=$profile;
                DELETE FROM inventory_scans WHERE account=$account AND binding=$binding AND profile=$profile;
                """;
            SetInventoryScope(cmd, account, binding, profile);
            cmd.Parameters.AddWithValue("$cutoff", clearedThrough);
            cmd.ExecuteNonQuery();
            tx.Commit();
            subscription.ClearSnapshot(profile, clearedThrough);
        }
    }

    private sealed record InventoryHistoryChange(HashSet<long>? CandidateTimes, bool CheckArchive);

    private static InventoryFolder[] CaptureInventoryHistory(string account, string root, string directory, InventoryFolder[] folders,
        CancellationToken ct, Dictionary<string, InventoryHistoryChange>? changes = null)
    {
        if (folders.Length == 0) return folders;
        string binding = InventoryBinding(root);
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(AppIdentity.DataDir);
        using var db = OpenInventoryHistory();
        using var tx = db.BeginTransaction();
        using var capture = db.CreateCommand();
        capture.Transaction = tx;
        capture.CommandText = """
            INSERT INTO inventory_scans(account,binding,profile,scanned_at,digest,modified_at)
            VALUES($account,$binding,$profile,$at,$digest,$modified)
            ON CONFLICT(account,binding,profile,scanned_at) DO UPDATE SET
                digest=excluded.digest, modified_at=excluded.modified_at
            WHERE $archive=0 AND excluded.digest != inventory_scans.digest
                AND (excluded.modified_at >= inventory_scans.modified_at OR EXISTS(
                    SELECT 1 FROM inventory_scan_sources
                    WHERE scan=inventory_scans.id AND name=$sourceName
                        AND (file_index<>$sourceIndex OR volume<>$sourceVolume)))
            RETURNING id;
            """;
        capture.Parameters.AddWithValue("$account", account);
        capture.Parameters.AddWithValue("$binding", binding);
        var profile = capture.Parameters.Add("$profile", SqliteType.Text);
        var at = capture.Parameters.Add("$at", SqliteType.Integer);
        var digest = capture.Parameters.Add("$digest", SqliteType.Text);
        var modified = capture.Parameters.Add("$modified", SqliteType.Integer);
        var archive = capture.Parameters.Add("$archive", SqliteType.Integer);
        var sourceName = capture.Parameters.Add("$sourceName", SqliteType.Text);
        var sourceIndex = capture.Parameters.Add("$sourceIndex", SqliteType.Integer);
        var sourceVolume = capture.Parameters.Add("$sourceVolume", SqliteType.Integer);

        using var saveSource = db.CreateCommand();
        saveSource.Transaction = tx;
        saveSource.CommandText = """
            INSERT INTO inventory_scan_sources(scan,name,file_index,volume)
            SELECT id,$name,$index,$volume FROM inventory_scans
            WHERE account=$account AND binding=$binding AND profile=$profile AND scanned_at=$at AND digest=$digest
            ON CONFLICT(scan) DO UPDATE SET name=excluded.name,file_index=excluded.file_index,volume=excluded.volume
            WHERE name<>excluded.name OR file_index<>excluded.file_index OR volume<>excluded.volume;
            """;
        saveSource.Parameters.AddWithValue("$account", account);
        saveSource.Parameters.AddWithValue("$binding", binding);
        var stampProfile = saveSource.Parameters.Add("$profile", SqliteType.Text);
        var stampAt = saveSource.Parameters.Add("$at", SqliteType.Integer);
        var stampDigest = saveSource.Parameters.Add("$digest", SqliteType.Text);
        var stampName = saveSource.Parameters.Add("$name", SqliteType.Text);
        var stampIndex = saveSource.Parameters.Add("$index", SqliteType.Integer);
        var stampVolume = saveSource.Parameters.Add("$volume", SqliteType.Integer);

        using var missing = db.CreateCommand();
        missing.Transaction = tx;
        missing.CommandText = """
            SELECT s.id FROM inventory_scans s LEFT JOIN inventory_snapshots p ON p.scan=s.id
            WHERE s.account=$account AND s.binding=$binding AND s.profile=$profile
                AND s.scanned_at=$at AND s.digest=$digest AND p.scan IS NULL;
            """;
        missing.Parameters.AddWithValue("$account", account);
        missing.Parameters.AddWithValue("$binding", binding);
        var missingProfile = missing.Parameters.Add("$profile", SqliteType.Text);
        var missingAt = missing.Parameters.Add("$at", SqliteType.Integer);
        var missingDigest = missing.Parameters.Add("$digest", SqliteType.Text);

        using var save = db.CreateCommand();
        save.Transaction = tx;
        save.CommandText = """
            INSERT INTO inventory_snapshots(scan,name,duration,categories) VALUES($scan,$name,$duration,$categories)
            ON CONFLICT(scan) DO UPDATE SET
                name=excluded.name, duration=excluded.duration, categories=excluded.categories;
            """;
        var savedScan = save.Parameters.Add("$scan", SqliteType.Integer);
        var savedName = save.Parameters.Add("$name", SqliteType.Text);
        var savedDuration = save.Parameters.Add("$duration", SqliteType.Real);
        var savedCategories = save.Parameters.Add("$categories", SqliteType.Blob);

        using var clear = db.CreateCommand();
        clear.Transaction = tx;
        clear.CommandText = "DELETE FROM inventory_counts WHERE scan=$scan; DELETE FROM inventory_unknown_counts WHERE scan=$scan;";
        var clearScan = clear.Parameters.Add("$scan", SqliteType.Integer);

        using var entry = db.CreateCommand();
        entry.Transaction = tx;
        entry.CommandText = "INSERT OR IGNORE INTO inventory_items(category,name) VALUES($category,$name);";
        var itemCategory = entry.Parameters.Add("$category", SqliteType.Text);
        var itemName = entry.Parameters.Add("$name", SqliteType.Text);

        using var count = db.CreateCommand();
        count.Transaction = tx;
        count.CommandText = """
            INSERT INTO inventory_counts(scan,item,quantity)
            SELECT $scan,id,$quantity FROM inventory_items WHERE category=$category AND name=$name
            ON CONFLICT(scan,item) DO UPDATE SET quantity=excluded.quantity;
            """;
        var countScan = count.Parameters.Add("$scan", SqliteType.Integer);
        var countCategory = count.Parameters.Add("$category", SqliteType.Text);
        var countName = count.Parameters.Add("$name", SqliteType.Text);
        var quantity = count.Parameters.Add("$quantity", SqliteType.Integer);

        using var unknown = db.CreateCommand();
        unknown.Transaction = tx;
        unknown.CommandText = """
            INSERT OR IGNORE INTO inventory_unknown_counts(scan,item)
            SELECT $scan,id FROM inventory_items WHERE category=$category AND name=$name;
            """;
        var unknownScan = unknown.Parameters.Add("$scan", SqliteType.Integer);
        var unknownCategory = unknown.Parameters.Add("$category", SqliteType.Text);
        var unknownName = unknown.Parameters.Add("$name", SqliteType.Text);

        bool Capture(string profileId, InventoryFile file, bool fromArchive)
        {
            ct.ThrowIfCancellationRequested();
            byte[] categories = JsonSerializer.SerializeToUtf8Bytes(file.Scan.Categories);
            profile.Value = missingProfile.Value = profileId;
            at.Value = missingAt.Value = file.Scan.ScannedAt.Ticks;
            modified.Value = file.Record.ModifiedAt.Ticks;
            digest.Value = missingDigest.Value = Convert.ToHexString(SHA256.HashData(categories));
            archive.Value = fromArchive ? 1 : 0;
            sourceName.Value = file.Source == null ? DBNull.Value : file.Record.Name;
            sourceIndex.Value = file.Source is { } source ? source.FileIndex : DBNull.Value;
            sourceVolume.Value = file.Source is { } volume ? (long)volume.Volume : DBNull.Value;
            void SaveSource()
            {
                if (file.Source == null) return;
                stampProfile.Value = profile.Value;
                stampAt.Value = at.Value;
                stampDigest.Value = digest.Value;
                stampName.Value = sourceName.Value;
                stampIndex.Value = sourceIndex.Value;
                stampVolume.Value = sourceVolume.Value;
                saveSource.ExecuteNonQuery();
            }
            long scanId;
            if (capture.ExecuteScalar() is long captured)
            {
                scanId = captured;
                clearScan.Value = scanId;
                clear.ExecuteNonQuery();
                countScan.Value = unknownScan.Value = scanId;
                foreach (var group in file.Scan.Categories)
                foreach (var item in group.Items)
                {
                    ct.ThrowIfCancellationRequested();
                    itemCategory.Value = group.Name;
                    itemName.Value = item.Name;
                    entry.ExecuteNonQuery();
                    if (item.Count is long known)
                    {
                        countCategory.Value = group.Name;
                        countName.Value = item.Name;
                        quantity.Value = known;
                        count.ExecuteNonQuery();
                    }
                    else
                    {
                        unknownCategory.Value = group.Name;
                        unknownName.Value = item.Name;
                        unknown.ExecuteNonQuery();
                    }
                }
            }
            else if (missing.ExecuteScalar() is long legacy) scanId = legacy;
            else
            {
                SaveSource();
                return false;
            }

            using var buffer = new MemoryStream();
            using (var compressor = new BrotliStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
                compressor.Write(categories);
            savedScan.Value = scanId;
            savedName.Value = file.Scan.Name;
            savedDuration.Value = file.Scan.DurationSeconds;
            savedCategories.Value = buffer.ToArray();
            save.ExecuteNonQuery();
            SaveSource();
            return true;
        }

        for (int index = 0; index < folders.Length; index++)
        {
            var folder = folders[index];
            string profileId = folder.Profile.Id;
            var scope = ReadInventoryRetention(db, tx, account, binding, profileId);
            long clearedThrough = ReadInventoryClearWatermark(db, tx, account, binding, profileId);
            if (clearedThrough > 0)
            {
                var files = folder.Files.Where(file => file.Scan.ScannedAt.Ticks > clearedThrough).ToArray();
                folders[index] = folder = folder with { Files = files, ClearedThrough = clearedThrough };
            }
            var now = DateTime.Now;
            long cutoff = scope.NormalCutoff(now);
            long newest = LatestInventoryScanAt(db, tx, account, binding, profileId);
            var changed = new HashSet<long>();
            var update = changes?.GetValueOrDefault(profileId);
            string archivePath = Path.Combine(directory, profileId, InventoryArchiveName);
            foreach (var file in folder.Files.DistinctBy(item => item.Scan.ScannedAt)
                .Where(file => update?.CandidateTimes?.Contains(file.Scan.ScannedAt.Ticks) != false)
                .Where(file => !scope.HasChangeLedger || file.Scan.ScannedAt.Ticks >= cutoff ||
                    file == folder.Files[0] && file.Scan.ScannedAt.Ticks >= newest))
                if (Capture(profileId, file, false)) changed.Add(file.Scan.ScannedAt.Ticks);
            if (update?.CheckArchive != false && File.Exists(archivePath))
                ImportInventoryArchive(db, tx, account, binding, profileId, archivePath, clearedThrough,
                    file => Capture(profileId, file, true), changed, ct);
            UpdateInventoryChangeLedger(db, tx, account, binding, profileId, scope, changed);
            ApplyInventoryRetention(db, tx, account, binding, profileId, scope, now);
        }
        ct.ThrowIfCancellationRequested();
        tx.Commit();
        return SortInventoryFolders(folders.Select(folder => folder with
        {
            Files = folder.Files.Chunk(16)
                .SelectMany(files => WithInventoryChanges(db, account, binding, folder.Profile.Id, files)).ToArray(),
            Records = ListInventoryRecords(db, account, binding, folder)
        }));
    }

    private static InventoryFolder[] SortInventoryFolders(IEnumerable<InventoryFolder> folders) =>
        folders.Where(folder => folder.Records.Length > 0 || folder.ClearedThrough > 0)
            .OrderByDescending(folder => folder.Records.FirstOrDefault()?.ScannedAt)
            .ThenByDescending(folder => folder.Records.FirstOrDefault()?.ModifiedAt)
            .ThenBy(folder => folder.Profile.Id, StringComparer.OrdinalIgnoreCase).ToArray();

    private static bool IsInventoryArchiveCurrent(SqliteConnection db, SqliteTransaction tx, string account,
        string binding, string profile, InventorySourceStamp source)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT 1 FROM inventory_archive_state
            WHERE account=$account AND binding=$binding AND profile=$profile AND version=$version
                AND modified_at=$modified AND bytes=$bytes AND file_index=$file AND volume=$volume;
            """;
        SetInventoryScope(cmd, account, binding, profile);
        SetInventoryArchiveStamp(cmd, source);
        return cmd.ExecuteScalar() is 1L;
    }

    private static void ImportInventoryArchive(SqliteConnection db, SqliteTransaction tx, string account, string binding,
        string profile, string path, long clearedThrough, Func<InventoryFile, bool> capture, HashSet<long> changed,
        CancellationToken ct)
    {
        FileStream? archiveStream;
        InventorySourceStamp source;
        try { archiveStream = OpenInventoryFile(path, out source, InventoryArchiveLimit); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
        using var stream = archiveStream;
        if (stream == null || IsInventoryArchiveCurrent(db, tx, account, binding, profile, source)) return;

        var imported = new HashSet<long>();
        tx.Save("inventory_archive");
        try
        {
            using var reader = new StreamReader(stream, InventoryEncoding, detectEncodingFromByteOrderMarks: false);
            foreach (var record in ReadInventoryArchive(reader, profile, ct))
                if (record.Scan.ScannedAt.Ticks > clearedThrough && capture(record))
                    imported.Add(record.Scan.ScannedAt.Ticks);

            // A completed read is keyed by the parser and the file, including archives filtered by a clear watermark.
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO inventory_archive_state(account,binding,profile,version,modified_at,bytes,file_index,volume)
                VALUES($account,$binding,$profile,$version,$modified,$bytes,$file,$volume)
                ON CONFLICT(account,binding,profile) DO UPDATE SET version=excluded.version,
                    modified_at=excluded.modified_at, bytes=excluded.bytes, file_index=excluded.file_index, volume=excluded.volume;
                """;
            SetInventoryScope(cmd, account, binding, profile);
            SetInventoryArchiveStamp(cmd, source);
            cmd.ExecuteNonQuery();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            tx.Rollback("inventory_archive");
            imported.Clear();
        }
        tx.Release("inventory_archive");
        changed.UnionWith(imported);
    }

    private static void SetInventoryArchiveStamp(SqliteCommand cmd, InventorySourceStamp source)
    {
        cmd.Parameters.AddWithValue("$version", InventoryArchiveParserVersion);
        cmd.Parameters.AddWithValue("$modified", source.ModifiedAt.Ticks);
        cmd.Parameters.AddWithValue("$bytes", source.Bytes);
        cmd.Parameters.AddWithValue("$file", source.FileIndex);
        cmd.Parameters.AddWithValue("$volume", (long)source.Volume);
    }

    private static InventoryRecord[] ListInventoryRecords(SqliteConnection db, string account, string binding, InventoryFolder folder)
    {
        string profile = folder.Profile.Id;
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT s.scanned_at,s.modified_at,p.name
            FROM inventory_scans s JOIN inventory_snapshots p ON p.scan=s.id
            WHERE s.account=$account AND s.binding=$binding AND s.profile=$profile ORDER BY s.scanned_at DESC;
            """;
        SetInventoryScope(cmd, account, binding, profile);
        using var reader = cmd.ExecuteReader();
        var records = folder.Files.Select(file => file.Record).ToList();
        var seen = records.Select(record => record.ScannedAt).ToHashSet();
        while (reader.Read())
        {
            var scanned = new DateTime(reader.GetInt64(0), DateTimeKind.Unspecified);
            if (!seen.Add(scanned)) continue;
            var modified = new DateTime(reader.GetInt64(1), DateTimeKind.Utc);
            records.Add(new(GetSavedInventoryRecordId(profile, scanned), reader.GetString(2), scanned,
                modified == DateTime.MinValue ? scanned : modified));
        }
        return records.OrderByDescending(record => record.ScannedAt).ToArray();
    }

    private static InventoryFile? ReadSavedInventoryRecord(string account, string root, string profile, InventoryRecord record)
    {
        lock (InventoryHistoryGate)
        {
            string binding = InventoryBinding(root);
            using var db = OpenInventoryHistory();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT p.name,p.duration,p.categories FROM inventory_scans s JOIN inventory_snapshots p ON p.scan=s.id
                WHERE s.account=$account AND s.binding=$binding AND s.profile=$profile AND s.scanned_at=$at;
                """;
            SetInventoryScope(cmd, account, binding, profile);
            cmd.Parameters.AddWithValue("$at", record.ScannedAt.Ticks);
            InventoryScan scan;
            using (var read = cmd.ExecuteReader())
            {
                if (!read.Read()) return null;
                using var buffer = read.GetStream(2);
                using var decompressor = new BrotliStream(buffer, CompressionMode.Decompress);
                if (JsonSerializer.Deserialize<InventoryCategory[]>(decompressor) is not { } categories) return null;
                scan = new InventoryScan(record.Id, read.GetString(0), record.ScannedAt, read.GetDouble(1), categories);
            }
            return WithInventoryChanges(db, account, binding, profile, new InventoryFile(record, scan));
        }
    }

    private static bool HasSavedInventoryItem(string account, string root, InventoryFolder[] folders, string category, string name)
    {
        if (folders.Length == 0) return false;
        lock (InventoryHistoryGate)
        {
            using var db = OpenInventoryHistory();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                WITH item AS (SELECT id FROM inventory_items WHERE category=$category AND name=$name)
                SELECT 1 FROM inventory_scans s JOIN inventory_snapshots p ON p.scan=s.id
                WHERE s.account=$account AND s.binding=$binding AND s.profile=$profile AND (
                    EXISTS (SELECT 1 FROM inventory_counts c WHERE c.scan=s.id AND c.item=(SELECT id FROM item)) OR
                    EXISTS (SELECT 1 FROM inventory_unknown_counts u WHERE u.scan=s.id AND u.item=(SELECT id FROM item))
                ) LIMIT 1;
                """;
            SetInventoryScope(cmd, account, InventoryBinding(root), "");
            var profile = cmd.Parameters["$profile"];
            cmd.Parameters.AddWithValue("$category", category);
            cmd.Parameters.AddWithValue("$name", name);
            foreach (var folder in folders)
            {
                profile.Value = folder.Profile.Id;
                if (cmd.ExecuteScalar() is 1L) return true;
            }
            return false;
        }
    }

    private static void SetInventoryScope(SqliteCommand cmd, string account, string binding, string profile)
    {
        cmd.Parameters.AddWithValue("$account", account);
        cmd.Parameters.AddWithValue("$binding", binding);
        cmd.Parameters.AddWithValue("$profile", profile);
    }

    private static InventoryFile WithInventoryChanges(SqliteConnection db, string account, string binding, string profile,
        InventoryFile file) => WithInventoryChanges(db, account, binding, profile, [file])[0];

    private static InventoryFile[] WithInventoryChanges(SqliteConnection db, string account, string binding, string profile,
        InventoryFile[] files)
    {
        if (files.Length == 0) return files;
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT t.value,i.category,i.name,c.quantity FROM json_each($dates) t
            JOIN inventory_counts c ON c.scan = (
                SELECT id FROM inventory_scans
                WHERE account=$account AND binding=$binding AND profile=$profile AND scanned_at < t.value
                ORDER BY scanned_at DESC LIMIT 1
            ) JOIN inventory_items i ON i.id=c.item;
            SELECT t.value,i.category,i.name,d.quantity_change FROM json_each($dates) t
            JOIN inventory_changes d ON d.account=$account AND d.binding=$binding AND d.profile=$profile AND d.scanned_at=t.value
            JOIN inventory_items i ON i.id=d.item;
            """;
        cmd.Parameters.AddWithValue("$account", account);
        cmd.Parameters.AddWithValue("$binding", binding);
        cmd.Parameters.AddWithValue("$profile", profile);
        cmd.Parameters.AddWithValue("$dates", JsonSerializer.Serialize(files.Select(file => file.Scan.ScannedAt.Ticks).Distinct()));
        using var rows = cmd.ExecuteReader();
        var previous = new Dictionary<(long, string, string), long>();
        while (rows.Read()) previous[(rows.GetInt64(0), rows.GetString(1), rows.GetString(2))] = rows.GetInt64(3);
        var savedChanges = new Dictionary<(long, string, string), long>();
        if (rows.NextResult())
            while (rows.Read()) savedChanges[(rows.GetInt64(0), rows.GetString(1), rows.GetString(2))] = rows.GetInt64(3);
        if (previous.Count == 0 && savedChanges.Count == 0) return files;
        return files.Select(file => file with
        {
            Scan = file.Scan with
            {
                Categories = file.Scan.Categories.Select(group => group with
                {
                    Items = group.Items.Select(item => item.Count is not long count ? item :
                        savedChanges.TryGetValue((file.Scan.ScannedAt.Ticks, group.Name, item.Name), out long change) ? item with { Change = change }
                        : previous.TryGetValue((file.Scan.ScannedAt.Ticks, group.Name, item.Name), out long prior)
                            ? item with { Change = count - prior } : item).ToList()
                }).ToArray()
            }
        }).ToArray();
    }

    private static IReadOnlyList<InventoryPoint> ReadInventoryHistory(string account, string root, string profile,
        string category, string name)
    {
        lock (InventoryHistoryGate)
        {
            if (!File.Exists(InventoryHistoryPath)) return [];
            try
            {
                using var db = OpenInventoryHistory();
                string binding = InventoryBinding(root);
                long cutoff = InventoryRetentionCutoff(ReadInventoryRetention(db, null, account, binding, profile).Period, DateTime.Now);
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    WITH item AS (SELECT id FROM inventory_items WHERE category=$category AND name=$name),
                    scans AS (
                        SELECT s.scanned_at,c.quantity FROM inventory_scans s
                        LEFT JOIN inventory_counts c ON c.scan=s.id AND c.item=(SELECT id FROM item)
                        WHERE s.account=$account AND s.binding=$binding AND s.profile=$profile AND s.scanned_at >= $cutoff
                    )
                    SELECT scanned_at,quantity FROM scans
                    UNION ALL
                    SELECT p.scanned_at,p.quantity FROM inventory_protected_counts p
                    WHERE p.account=$account AND p.binding=$binding AND p.profile=$profile
                        AND p.item=(SELECT id FROM item) AND p.scanned_at >= $cutoff
                        AND NOT EXISTS (SELECT 1 FROM scans s WHERE s.scanned_at=p.scanned_at)
                    ORDER BY scanned_at;
                    """;
                SetInventoryScope(cmd, account, binding, profile);
                cmd.Parameters.AddWithValue("$category", category);
                cmd.Parameters.AddWithValue("$name", name);
                cmd.Parameters.AddWithValue("$cutoff", cutoff);
                using var reader = cmd.ExecuteReader();
                var points = new List<InventoryPoint>();
                while (reader.Read())
                    points.Add(new(new DateTime(reader.GetInt64(0), DateTimeKind.Unspecified),
                        reader.IsDBNull(1) ? null : reader.GetInt64(1)));
                return points;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException)
            {
                throw new InventoryFault(503, "无法读取背包历史");
            }
        }
    }
}
