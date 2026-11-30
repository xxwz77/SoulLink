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
using Microsoft.Data.Sqlite;

namespace SoulLink.Services;

public static partial class BgiDataCenter
{
    private static readonly Lock InventoryHistoryGate = new();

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
                CREATE TABLE IF NOT EXISTS inventory_snapshots (
                    scan INTEGER PRIMARY KEY REFERENCES inventory_scans(id) ON DELETE CASCADE,
                    name TEXT NOT NULL,
                    duration REAL NOT NULL,
                    categories BLOB NOT NULL
                );
                CREATE TABLE IF NOT EXISTS inventory_archive_imports (
                    account TEXT COLLATE NOCASE NOT NULL,
                    binding TEXT NOT NULL,
                    profile TEXT COLLATE NOCASE NOT NULL,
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

    private static InventoryFolder[] CaptureInventoryHistory(string account, string root, InventoryFolder[] folders,
        CancellationToken ct)
    {
        if (folders.Length == 0) return folders;
        string binding = InventoryBinding(root);
        lock (InventoryHistoryGate)
        {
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
                    AND excluded.modified_at >= inventory_scans.modified_at
                RETURNING id;
                """;
            capture.Parameters.AddWithValue("$account", account);
            capture.Parameters.AddWithValue("$binding", binding);
            var profile = capture.Parameters.Add("$profile", SqliteType.Text);
            var at = capture.Parameters.Add("$at", SqliteType.Integer);
            var digest = capture.Parameters.Add("$digest", SqliteType.Text);
            var modified = capture.Parameters.Add("$modified", SqliteType.Integer);
            var archive = capture.Parameters.Add("$archive", SqliteType.Integer);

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
            clear.CommandText = "DELETE FROM inventory_counts WHERE scan=$scan;";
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

            bool Capture(string profileId, InventoryFile file, bool fromArchive)
            {
                ct.ThrowIfCancellationRequested();
                byte[] categories = JsonSerializer.SerializeToUtf8Bytes(file.Scan.Categories);
                profile.Value = missingProfile.Value = profileId;
                at.Value = missingAt.Value = file.Scan.ScannedAt.Ticks;
                modified.Value = file.Record.ModifiedAt.Ticks;
                digest.Value = missingDigest.Value = Convert.ToHexString(SHA256.HashData(categories));
                archive.Value = fromArchive ? 1 : 0;
                long scanId;
                if (capture.ExecuteScalar() is long captured)
                {
                    scanId = captured;
                    clearScan.Value = scanId;
                    clear.ExecuteNonQuery();
                    countScan.Value = scanId;
                    foreach (var group in file.Scan.Categories)
                    foreach (var item in group.Items)
                    {
                        ct.ThrowIfCancellationRequested();
                        itemCategory.Value = countCategory.Value = group.Name;
                        itemName.Value = countName.Value = item.Name;
                        quantity.Value = item.Count;
                        entry.ExecuteNonQuery();
                        count.ExecuteNonQuery();
                    }
                }
                else if (missing.ExecuteScalar() is long legacy) scanId = legacy;
                else return false;

                using var buffer = new MemoryStream();
                using (var compressor = new BrotliStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
                    compressor.Write(categories);
                savedScan.Value = scanId;
                savedName.Value = file.Scan.Name;
                savedDuration.Value = file.Scan.DurationSeconds;
                savedCategories.Value = buffer.ToArray();
                save.ExecuteNonQuery();
                return true;
            }

            foreach (var folder in folders)
            {
                string profileId = folder.Profile.Id;
                var scope = ReadInventoryRetention(db, tx, account, binding, profileId);
                var now = DateTime.Now;
                long cutoff = scope.NormalCutoff(now);
                long newest = LatestInventoryScanAt(db, tx, account, binding, profileId);
                var changed = new HashSet<long>();
                bool CaptureChange(string id, InventoryFile file, bool isArchive)
                {
                    if (!Capture(id, file, isArchive)) return false;
                    changed.Add(file.Scan.ScannedAt.Ticks);
                    return true;
                }
                string archivePath = Path.Combine(InventoryDirectory(root), profileId, InventoryArchiveName);
                bool seed = File.Exists(archivePath) && ShouldImportInventoryArchive(db, tx, account, binding, profileId);
                foreach (var file in folder.Files.DistinctBy(item => item.Scan.ScannedAt)
                    .Where(file => !scope.HasChangeLedger || file.Scan.ScannedAt.Ticks >= cutoff ||
                        file == folder.Files[0] && file.Scan.ScannedAt.Ticks >= newest))
                    CaptureChange(profileId, file, false);
                if (seed)
                    ImportInventoryArchive(db, tx, account, binding, profileId, archivePath, CaptureChange, ct);
                UpdateInventoryChangeLedger(db, tx, account, binding, profileId, scope, changed);
                ApplyInventoryRetention(db, tx, account, binding, profileId, scope, now);
            }
            ct.ThrowIfCancellationRequested();
            tx.Commit();
            return folders.Select(folder => folder with
            {
                Files = folder.Files.Select(file => WithInventoryChanges(db, account, binding, folder.Profile.Id, file)).ToArray(),
                Records = ListInventoryRecords(db, account, binding, folder)
            }).Where(folder => folder.Records.Length > 0)
                .OrderByDescending(folder => (folder.Files.FirstOrDefault()?.Record ?? folder.Records[0]).ScannedAt)
                .ThenByDescending(folder => (folder.Files.FirstOrDefault()?.Record ?? folder.Records[0]).ModifiedAt)
                .ThenBy(folder => folder.Profile.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    private static bool ShouldImportInventoryArchive(SqliteConnection db, SqliteTransaction tx, string account,
        string binding, string profile)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT NOT EXISTS (
                SELECT 1 FROM inventory_archive_imports WHERE account=$account AND binding=$binding AND profile=$profile
            ) AND NOT EXISTS (
                SELECT 1 FROM inventory_scans s JOIN inventory_snapshots p ON p.scan=s.id
                WHERE s.account=$account AND s.binding=$binding AND s.profile=$profile
                LIMIT 1 OFFSET 1
            );
            """;
        SetInventoryScope(cmd, account, binding, profile);
        return cmd.ExecuteScalar() is 1L;
    }

    private static void ImportInventoryArchive(SqliteConnection db, SqliteTransaction tx, string account, string binding,
        string profile, string path, Func<string, InventoryFile, bool, bool> capture, CancellationToken ct)
    {
        tx.Save("inventory_archive");
        try
        {
            using var stream = OpenInventoryFile(path, out _, InventoryArchiveLimit);
            if (stream != null)
            {
                using var reader = new StreamReader(stream, InventoryEncoding, detectEncodingFromByteOrderMarks: false);
                bool imported = false;
                foreach (var record in ReadInventoryArchive(reader, profile, ct))
                    imported |= capture(profile, record, true);
                if (imported)
                {
                    using var cmd = db.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT OR IGNORE INTO inventory_archive_imports(account,binding,profile) VALUES($account,$binding,$profile);";
                    SetInventoryScope(cmd, account, binding, profile);
                    cmd.ExecuteNonQuery();
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            tx.Rollback("inventory_archive");
        }
        tx.Release("inventory_archive");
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
                SELECT 1 FROM inventory_scans s JOIN inventory_snapshots p ON p.scan=s.id
                JOIN inventory_counts c ON c.scan=s.id
                WHERE s.account=$account AND s.binding=$binding AND s.profile=$profile AND c.item=(
                    SELECT id FROM inventory_items WHERE category=$category AND name=$name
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
        InventoryFile file)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT i.category,i.name,c.quantity FROM inventory_counts c JOIN inventory_items i ON i.id=c.item
            WHERE c.scan = (
                SELECT id FROM inventory_scans
                WHERE account=$account AND binding=$binding AND profile=$profile AND scanned_at < $at
                ORDER BY scanned_at DESC LIMIT 1
            );
            SELECT i.category,i.name,d.quantity_change FROM inventory_changes d JOIN inventory_items i ON i.id=d.item
            WHERE d.account=$account AND d.binding=$binding AND d.profile=$profile AND d.scanned_at=$at;
            """;
        cmd.Parameters.AddWithValue("$account", account);
        cmd.Parameters.AddWithValue("$binding", binding);
        cmd.Parameters.AddWithValue("$profile", profile);
        cmd.Parameters.AddWithValue("$at", file.Scan.ScannedAt.Ticks);
        using var rows = cmd.ExecuteReader();
        var previous = new Dictionary<(string, string), long>();
        while (rows.Read()) previous[(rows.GetString(0), rows.GetString(1))] = rows.GetInt64(2);
        var savedChanges = new Dictionary<(string, string), long>();
        if (rows.NextResult())
            while (rows.Read()) savedChanges[(rows.GetString(0), rows.GetString(1))] = rows.GetInt64(2);
        if (previous.Count == 0 && savedChanges.Count == 0) return file;
        return file with
        {
            Scan = file.Scan with
            {
                Categories = file.Scan.Categories.Select(group => group with
                {
                    Items = group.Items.Select(item => savedChanges.TryGetValue((group.Name, item.Name), out long change)
                        ? item with { Change = change }
                        : previous.TryGetValue((group.Name, item.Name), out long prior)
                            ? item with { Change = item.Count - prior } : item).ToList()
                }).ToArray()
            }
        };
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
