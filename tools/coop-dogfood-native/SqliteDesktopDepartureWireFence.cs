using Microsoft.Data.Sqlite;

namespace SoulLink.CoopDogfood.Native;

// Optional separately provisioned local store. No new table or migration in old
// client journals. Without this exact store identity no departure POST runs.
internal sealed class SqliteDesktopDepartureWireFence : IDesktopDepartureWireFence
{
    private const int ApplicationId = 0x534C4446, Version = 1;
    private const int Limit = 50000;
    private readonly string _path;
    private readonly Guid _id;

    private SqliteDesktopDepartureWireFence(string path, Guid id)
    {
        if (!Path.IsPathFullyQualified(path) || id == Guid.Empty)
            throw new ArgumentException("Explicit local path and fence identity are required.");
        _path = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows() && _path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("Network fence paths are not supported.");
        _id = id;
    }

    internal static SqliteDesktopDepartureWireFence CreateNew(string path, Guid id)
    {
        var fence = new SqliteDesktopDepartureWireFence(path, id);
        using (new FileStream(fence._path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        using var db = fence.Connect();
        using var tx = db.BeginTransaction(deferred: false);
        using var schema = db.CreateCommand();
        schema.Transaction = tx;
        schema.CommandText = $"""
            PRAGMA application_id={ApplicationId};
            PRAGMA user_version={Version};
            CREATE TABLE FenceMeta(Id TEXT NOT NULL PRIMARY KEY) STRICT;
            INSERT INTO FenceMeta VALUES($id);
            CREATE TABLE Sends(Account TEXT NOT NULL, Room TEXT NOT NULL, Seat TEXT NOT NULL, Attempt TEXT NOT NULL,
                Operation INTEGER NOT NULL, PRIMARY KEY(Account,Room,Seat,Attempt,Operation)) STRICT;
            """;
        schema.Parameters.AddWithValue("$id", id.ToString("N"));
        schema.ExecuteNonQuery();
        tx.Commit();
        return OpenExisting(path, id);
    }

    internal static SqliteDesktopDepartureWireFence OpenExisting(string path, Guid id)
    {
        var fence = new SqliteDesktopDepartureWireFence(path, id);
        using var db = fence.Connect();
        if (!fence.Matches(db, null)) throw new IOException("Departure fence identity does not match. Not reset.");
        return fence;
    }

    public bool TryBegin(CoopSelection target, Guid attempt, DesktopDepartureOperation operation)
    {
        if (target.Account == Guid.Empty || target.Room == Guid.Empty || target.Seat == Guid.Empty ||
            attempt == Guid.Empty || operation is not (DesktopDepartureOperation.Request or DesktopDepartureOperation.Claim or DesktopDepartureOperation.Cancel))
            return false;
        try
        {
            using var db = Connect();
            using var tx = db.BeginTransaction(deferred: false);
            if (!Matches(db, tx)) return false;
            using var write = db.CreateCommand();
            write.Transaction = tx;
            write.CommandText = $"""
                INSERT OR IGNORE INTO Sends(Account, Room, Seat, Attempt, Operation)
                SELECT $account,$room,$seat,$attempt,$operation WHERE (SELECT COUNT(*) FROM Sends)<{Limit};
                """;
            write.Parameters.AddWithValue("$account", target.Account.ToString("N"));
            write.Parameters.AddWithValue("$room", target.Room.ToString("N"));
            write.Parameters.AddWithValue("$seat", target.Seat.ToString("N"));
            write.Parameters.AddWithValue("$attempt", attempt.ToString("N"));
            write.Parameters.AddWithValue("$operation", (int)operation);
            bool inserted = write.ExecuteNonQuery() == 1;
            tx.Commit();
            return inserted;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    private SqliteConnection Connect()
    {
        if (!File.Exists(_path) || (File.GetAttributes(_path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Expected a dedicated local fence file.");
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 1
        }.ToString());
        try
        {
            db.Open();
            using var durability = db.CreateCommand();
            durability.CommandText = "PRAGMA synchronous=FULL;";
            durability.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private bool Matches(SqliteConnection db, SqliteTransaction? tx)
    {
        using var check = db.CreateCommand();
        check.Transaction = tx;
        check.CommandText = "PRAGMA application_id;";
        if (Convert.ToInt32(check.ExecuteScalar()) != ApplicationId) return false;
        check.CommandText = "PRAGMA user_version;";
        if (Convert.ToInt32(check.ExecuteScalar()) != Version) return false;
        check.CommandText = "SELECT Id FROM FenceMeta LIMIT 2;";
        using var rows = check.ExecuteReader();
        return rows.Read() && rows.GetString(0) == _id.ToString("N") && !rows.Read();
    }
}
