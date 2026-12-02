using System.Text;
using Microsoft.Data.Sqlite;
using SoulLink.Services;

var root = Directory.CreateTempSubdirectory("SoulLink-BgiIngest-");
try
{
    CheckLineFraming();
    CheckFileCheckpoints(root.FullName);
    Console.WriteLine("BGI ingest checks passed");
}
finally
{
    IngestCursorStore.ShutdownForTest();
    root.Delete(recursive: true);
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void CheckLineFraming()
{
    byte[] text = Encoding.UTF8.GetBytes("第一行\r\n摩拉\n未写完");
    using var log = new MemoryStream(text);
    var reader = new BgiLogReadCursor();
    var collected = new StringBuilder();
    var oneByte = new byte[1];
    for (int i = 0; i < text.Length; i++) collected.Append(reader.Read(log, oneByte, 1));
    const string completeLines = "第一行\r\n摩拉\n";
    int boundary = Encoding.UTF8.GetByteCount(completeLines);
    Check(collected.ToString() == completeLines, "Split UTF-8 and CRLF must preserve the original text");
    Check(reader.Offset == text.Length && reader.CommittedOffset == boundary,
        "EOF with a pending line must retain its last complete byte offset");

    using var wroteRest = new MemoryStream(Encoding.UTF8.GetBytes(completeLines + "未写完的一行\n"));
    reader.Reset(boundary);
    var buffer = new byte[1024];
    Check(reader.Read(wroteRest, buffer, buffer.Length) == "未写完的一行\n", "Restart must recover the whole pending line");

    using var longLine = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 65_540) + "同一行\n下一条\n"));
    var largeBuffer = new byte[65_540];
    reader.Reset();
    Check(reader.Read(longLine, largeBuffer, largeBuffer.Length) == "" && reader.CommittedOffset == 0,
        "Offset must stay aligned while skipping an oversized unfinished line");
    Check(reader.Read(longLine, buffer, buffer.Length) == "下一条\n" && reader.CommittedOffset == longLine.Length,
        "A continuation of the dropped line must not appear as a separate event");

    using var bom = new MemoryStream([..Encoding.UTF8.Preamble, .."BOM first line\n"u8]);
    reader.Reset();
    Check(reader.Read(bom, buffer, 1) == "" && reader.Read(bom, buffer, buffer.Length) == "BOM first line\n"
        && reader.CommittedOffset == bom.Length, "UTF-8 BOM may span reads without affecting the first log line or the cursor");
    Check(reader.LastChunkOffset == Encoding.UTF8.Preamble.Length && reader.LastLineEnds.Span[0] == "BOM first line\n"u8.Length,
        "Source line positions exclude the BOM while keeping its physical size in the cursor");
}

static void CheckFileCheckpoints(string root)
{
    const string account = "fixture";
    const string name = "better-genshin-impact20261130.log";
    string first = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "first")).FullName, name);
    string second = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "second")).FullName, name);
    string database = Path.Combine(root, "test.sqlite");
    File.WriteAllText(first, "old prefix\n");
    File.WriteAllText(second, "independent prefix\n");

    using (var sqlite = new SqliteConnection($"Data Source={database};Pooling=False"))
    {
        sqlite.Open();
        using var cmd = sqlite.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE ingest_cursor(account TEXT, src_file TEXT, cursor INTEGER, file_length INTEGER,
                file_write_ticks INTEGER, updated_at_ms INTEGER, first_seen_ms INTEGER, PRIMARY KEY(account, src_file));
            INSERT INTO ingest_cursor VALUES ($account,$name,11,11,0,0,0);
            """;
        cmd.Parameters.AddWithValue("$account", account);
        cmd.Parameters.AddWithValue("$name", name);
        cmd.ExecuteNonQuery();
    }
    IngestCursorStore.UseIsolatedForTest(database);

    static FileStream Open(string file) => new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    using var original = Open(first);
    using var other = Open(second);
    string originalId = BgiLogFileIdentity.Read(original);
    string otherId = BgiLogFileIdentity.Read(other);
    Check(IngestCursorStore.LoadCursor(account, first, originalId, original.Length).Offset == 11,
        "Legacy SQLite cursor should survive migration for the current path");
    Check(IngestCursorStore.LoadCursor(account, second, otherId, other.Length).Offset == -1,
        "A second directory using the same daily filename must not inherit the first cursor");

    string fingerprint = BgiLogFileIdentity.Fingerprint(original, 11);
    IngestCursorStore.Flush(account, first, originalId, fingerprint, 11, original.Length, 0);
    File.AppendAllText(first, "another line\n");
    using (var appended = Open(first))
    {
        Check(BgiLogFileIdentity.Read(appended) == originalId && BgiLogFileIdentity.Fingerprint(appended, 11) == fingerprint,
            "Appending must not invalidate a saved prefix");
        Check(IngestCursorStore.LoadCursor(account, first, originalId, appended.Length) == (11, fingerprint),
            "A longer file with the same identity retains its saved cursor");
        Check(IngestCursorStore.TrimWriteThrottleCache(DateTimeOffset.UtcNow) == 0,
            "Recent writes retain their in-memory throttle state");
        Check(IngestCursorStore.TrimWriteThrottleCache(DateTimeOffset.UtcNow.AddHours(3)) == 1,
            "Idle throttle state expires without waiting for a restart");
        Check(IngestCursorStore.LoadCursor(account, first, originalId, appended.Length) == (11, fingerprint),
            "Clearing the throttle cache must keep persisted progress");
    }

    using (var writer = new FileStream(first, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        writer.Write(Encoding.UTF8.GetBytes("new prefix\nreplacement line\n"));
    using (var overwritten = Open(first))
        Check(BgiLogFileIdentity.Fingerprint(overwritten, 11) != fingerprint,
            "Rewriting the same file in place invalidates the old prefix fingerprint");

    string replacement = Path.Combine(root, "replacement.log");
    File.WriteAllText(replacement, "replacement prefix is longer\n");
    original.Dispose();
    File.Move(replacement, first, overwrite: true);
    using var rotated = Open(first);
    Check(BgiLogFileIdentity.Read(rotated) != originalId, "Windows file identity must distinguish the replacement from the original file");
    Check(IngestCursorStore.LoadCursor(account, first, BgiLogFileIdentity.Read(rotated), rotated.Length).Offset == -1,
        "A larger replacement using the same path must restart at byte zero");
    Check(IngestCursorStore.All().Single().SrcFile == name, "Status must continue to expose only the daily filename");

    IngestCursorStore.Flush(account, first, BgiLogFileIdentity.Read(rotated), "", rotated.Length, rotated.Length, 0, projectionOnly: true);
    Check(IngestCursorStore.All().Single().Cursor == rotated.Length, "The diagnostic mirror exposes committed progress");
    Check(IngestCursorStore.LoadCursor(account, first, BgiLogFileIdentity.Read(rotated), rotated.Length).Offset == -1,
        "When the run database is missing, its diagnostic mirror must not skip any restored log bytes");
    IngestCursorStore.Flush("other-fixture", second, otherId, "", other.Length, other.Length, 0);
    Check(IngestCursorStore.ReadStatuses(new[] { account.ToUpperInvariant() }).Single().Account == account,
        "Diagnostic scope accepts the requested account and excludes independent cursors");
    Check(IngestCursorStore.ReadStatuses(Array.Empty<string>()).Count == 0,
        "An empty diagnostic scope returns no records");
}
