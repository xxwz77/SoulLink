using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SoulLink.Services;
using static SoulLink.Services.GameArchiveEngine;
using static SoulLink.Services.BgiDataCenter;

namespace SoulLink.Plugins.GameArchive;

internal sealed class ArchiveFile
{
    public Archive Data { get; set; } = new();
    public List<Goal> Goals { get; set; } = [];
    public List<CalendarItem> Calendar { get; set; } = [];
    public string Revision { get; set; } = "";
    public DateTime? Imported { get; set; }
    public ArchiveFile Copy() => JsonSerializer.Deserialize<ArchiveFile>(JsonSerializer.SerializeToUtf8Bytes(this))!;
}

// The account name is also the key used by the existing account-history purge.
internal sealed record Owner(string Profile, string Id, string User);

internal sealed class ArchiveStore(string directory, Owner owner, Action check)
{
    private const int MaxBytes = 64 * 1024 * 1024;
    private readonly string _path = Path.Combine(directory, "game-archive.sqlite");
    private static readonly Lazy<Dictionary<string,string>> Categories = new(() =>
    {
        using var stream = typeof(BgiDataCenter).Assembly.GetManifestResourceStream("SoulLink.BgiInventoryCatalog.json")
            ?? throw new InvalidDataException("背包目录缺失。");
        using var doc = JsonDocument.Parse(stream);
        var map = new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
            map.TryAdd(item.GetProperty("name").GetString()!, item.GetProperty("category").GetString()!);
        foreach (var name in new[]{"摩拉","原石","创世结晶","纠缠之缘","相遇之缘","无主的星辉","无主的星尘"})
            map[name] = "抽卡资源&摩拉";
        return map;
    });

    private const string Scope = "profile=$p AND id=$id AND account=$a";
    private const string Role = Scope + " AND uid=$u";

    private SqliteConnection Open(bool write)
    {
        check();
        var db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = _path, Pooling = false, DefaultTimeout = 4,
            Mode = write ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly
        }.ToString());
        try
        {
            db.Open();
            if (write)
            {
                using var schema = db.CreateCommand();
                schema.CommandText = """
                    CREATE TABLE IF NOT EXISTS archive_roles (
                        profile TEXT, id TEXT, account TEXT COLLATE NOCASE, uid TEXT, revision TEXT, body BLOB,
                        PRIMARY KEY(profile,id,account,uid));
                    CREATE TABLE IF NOT EXISTS archive_snapshots (
                        seq INTEGER PRIMARY KEY, profile TEXT, id TEXT, account TEXT COLLATE NOCASE,
                        uid TEXT, stamp INTEGER, scan TEXT, counts BLOB);
                    CREATE INDEX IF NOT EXISTS archive_role_scans ON archive_snapshots(profile,id,account,uid,seq DESC);
                    CREATE TABLE IF NOT EXISTS archive_preferences (
                        profile TEXT, id TEXT, account TEXT COLLATE NOCASE, uid TEXT,
                        PRIMARY KEY(profile,id,account));
                    """;
                schema.ExecuteNonQuery();
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private SqliteCommand Command(SqliteConnection db, SqliteTransaction tx, string sql, string uid="")
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$p",owner.Profile);
        cmd.Parameters.AddWithValue("$id",owner.Id);
        cmd.Parameters.AddWithValue("$a",owner.User);
        if (uid != "") cmd.Parameters.AddWithValue("$u",uid);
        return cmd;
    }

    private string Preferred(SqliteConnection db, SqliteTransaction tx)
    {
        using var query = Command(db, tx, "SELECT uid FROM archive_preferences WHERE "+Scope);
        return query.ExecuteScalar() as string ?? "";
    }

    internal (string[] Roles, string Published) List()
    {
        check();
        if (!File.Exists(_path)) return ([], "");
        using var db = Open(false);
        using var tx = db.BeginTransaction(deferred:true);
        string active = Preferred(db,tx);
        using var query = Command(db,tx,"SELECT uid FROM archive_roles WHERE "+Scope+" ORDER BY uid");
        using var rows = query.ExecuteReader();
        var ids = new List<string>();
        while (rows.Read()) ids.Add(rows.GetString(0));
        check();
        return (ids.ToArray(),active);
    }

    internal ArchiveFile Load(string uid)
    {
        check();
        if (!IsUid(uid)) throw new InvalidDataException("请填写 9 或 10 位 UID。");
        if (File.Exists(_path))
        {
            using var db = Open(false);
            using var tx = db.BeginTransaction(deferred:true);
            using var query = Command(db,tx,"SELECT body FROM archive_roles WHERE "+Role,uid);
            if (query.ExecuteScalar() is byte[] bytes)
            {
                var file = JsonSerializer.Deserialize<ArchiveFile>(bytes);
                if (file?.Data?.Uid != uid) throw new InvalidDataException("本地档案身份不匹配。");
                check();
                return file;
            }
        }
        return new ArchiveFile { Data = new Archive { Uid=uid } };
    }

    internal void Save(ArchiveFile file, bool inventoryChanged)
    {
        string uid = file.Data.Uid;
        if (!IsUid(uid)) throw new InvalidDataException("UID 不合法。");
        string previous = file.Revision;
        var next = Guid.NewGuid().ToString("N");
        file.Revision = next;
        try
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(file);
            if (bytes.Length > MaxBytes) throw new InvalidDataException("单个档案超过 64 MB，未保存。");
            byte[]? counts = null;
            if (inventoryChanged && file.Data.Good.ContainsKey("materials"))
            {
                var rows = Rows(file.Data,"materials");
                if (rows.Select(x=>x.Name).Distinct().Count()!=rows.Length ||
                    rows.Any(x=>x.Name!=x.Name.Trim() || x.Name.Length>160))
                    throw new InvalidDataException("有同名或无效的物品，请检查材料键。");
                counts = JsonSerializer.SerializeToUtf8Bytes(rows.ToDictionary(r=>r.Name,r=>r.Count));
                if (counts.Length > 2*1024*1024) throw new InvalidDataException("材料表超过 2 MB。");
            }
            using var db = Open(true);
            using var tx = db.BeginTransaction();
            using var write = Command(db,tx, previous=="" ?
                "INSERT OR IGNORE INTO archive_roles VALUES ($p,$id,$a,$u,$next,$body)" :
                "UPDATE archive_roles SET revision=$next,body=$body WHERE "+Role+" AND revision=$prior",uid);
            write.Parameters.AddWithValue("$next",next);
            write.Parameters.AddWithValue("$body",bytes);
            if (previous!="") write.Parameters.AddWithValue("$prior",previous);
            if (write.ExecuteNonQuery()!=1) throw new InvalidOperationException("档案已变更，请刷新后再试。");
            if (counts!=null)
            {
                using var add = Command(db,tx,"INSERT INTO archive_snapshots(profile,id,account,uid,stamp,scan,counts) "+
                    "VALUES ($p,$id,$a,$u,$stamp,$scan,$counts)",uid);
                add.Parameters.AddWithValue("$stamp",DateTime.UtcNow.Ticks);
                add.Parameters.AddWithValue("$scan",next);
                add.Parameters.AddWithValue("$counts",counts);
                add.ExecuteNonQuery();
                using var prune = Command(db,tx,"DELETE FROM archive_snapshots WHERE "+Role+
                    " AND seq NOT IN (SELECT seq FROM archive_snapshots WHERE "+Role+" ORDER BY seq DESC LIMIT 31)",uid);
                prune.ExecuteNonQuery();
            }
            check();
            tx.Commit();
        }
        catch { file.Revision = previous; throw; }
    }

    internal void Publish(string uid, string expected)
    {
        using var db = Open(true);
        using var tx = db.BeginTransaction();
        if (Preferred(db,tx)!=expected) throw new InvalidOperationException("来源已变更，请刷新。");
        using var clear = Command(db,tx,"DELETE FROM archive_preferences WHERE "+Scope);
        clear.ExecuteNonQuery();
        if (uid!="")
        {
            using var insert = Command(db,tx,"INSERT INTO archive_preferences SELECT $p,$id,$a,$u "+
                "WHERE EXISTS (SELECT 1 FROM archive_snapshots WHERE "+Role+")",uid);
            if (!IsUid(uid) || insert.ExecuteNonQuery()!=1)
                throw new InvalidDataException("请先导入含材料数量的 GOOD 文件。");
        }
        check();
        tx.Commit();
    }

    internal void Delete(ArchiveFile file)
    {
        using var db = Open(true);
        using var tx = db.BeginTransaction();
        using var remove = Command(db,tx,"DELETE FROM archive_roles WHERE "+Role+" AND revision=$version",file.Data.Uid);
        remove.Parameters.AddWithValue("$version",file.Revision);
        if(remove.ExecuteNonQuery()!=1) throw new InvalidOperationException("档案已变更，请刷新。");
        foreach (string table in new[]{"archive_snapshots","archive_preferences"})
        {
            using var cleanup = Command(db,tx,"DELETE FROM "+table+" WHERE "+Role,file.Data.Uid);
            cleanup.ExecuteNonQuery();
        }
        check();
        tx.Commit();
    }

    internal byte[] Snapshot()
    {
        check();
        if (!File.Exists(_path)) return [];
        using var db = Open(false);
        using var tx = db.BeginTransaction(deferred:true);
        string uid = Preferred(db,tx);
        if (!IsUid(uid)) return [];
        using var query = Command(db,tx,"SELECT stamp,scan,counts FROM archive_snapshots WHERE "+Role+" ORDER BY seq ASC LIMIT 31",uid);
        using var reader = query.ExecuteReader();
        var scans = new List<InventoryScan>();
        Dictionary<string,int>? prior = null;
        while (reader.Read())
        {
            var stamp = new DateTime(reader.GetInt64(0),DateTimeKind.Utc).ToLocalTime();
            var counts = JsonSerializer.Deserialize<Dictionary<string,int>>((byte[])reader[2])!;
            var categories = counts.GroupBy(kv=>Categories.Value.GetValueOrDefault(kv.Key,"材料")).Select(group=>
            {
                var items = group.Select(kv=>new InventoryItem(kv.Key,kv.Value,
                    prior!=null && prior.TryGetValue(kv.Key,out var before) ? (long)kv.Value-before : null)).ToList();
                return new InventoryCategory(group.Key,items.Count,items.Count,items);
            }).ToList();
            scans.Add(new(reader.GetString(1),"导入 "+stamp.ToString("yyyy-MM-dd HH:mm:ss"),stamp,0,categories));
            prior = counts;
        }
        if (scans.Count==0) return [];
        scans.Reverse();
        byte[] output;
        do
        {
            output = JsonSerializer.SerializeToUtf8Bytes(new InventoryFeed(1,owner.Id,
                new("archive:"+uid,"游戏档案 · "+uid),true,scans.ToArray()));
            if (output.Length <= 16 * 1024 * 1024) break;
            if (scans.Count==1) throw new InvalidDataException("单次背包记录过大。");
            scans.RemoveRange((scans.Count+1)/2,scans.Count/2);
        } while(true);
        check();
        return output;
    }
}
