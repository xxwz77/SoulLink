using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace SoulLink.CoopDogfood.Native;

// A separate local journal, not config or an event log. Caller must explicitly
// provision it in its own trusted, local directory and retain its expected ID.
// Opening a missing/foreign/corrupt database never creates or resets it.
internal sealed class SqliteCoopJournal : INativeCoopJournal
{
    private const int Format = 1, ApplicationId = 0x534C434A; // SLCJ
    private const int MaxBody = 1024 * 1024;
    private readonly Lock _gate = new();
    private readonly string _path;
    private readonly Guid _id;
    private readonly Guid _writer = Guid.NewGuid();
    private readonly Dictionary<Guid, AccountState> _seen = new();
    private static readonly JsonSerializerOptions Json = new()
    {
        MaxDepth = 18,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private SqliteCoopJournal(string path, Guid id)
    {
        if (!Path.IsPathFullyQualified(path) || id == Guid.Empty) throw new ArgumentException("An explicit journal identity and absolute local path are required.");
        _path = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows() && _path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("Network journal paths are not supported.");
        _id = id;
    }

    internal static SqliteCoopJournal CreateNew(string path, Guid id)
    {
        var journal = new SqliteCoopJournal(path, id);
        using (new FileStream(journal._path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        using var db = journal.Connect();
        using (var setup = db.CreateCommand())
        {
            setup.CommandText = "PRAGMA journal_mode=DELETE;";
            if (!string.Equals(setup.ExecuteScalar() as string, "delete", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Could not establish the co-op journal transaction policy.");
        }
        using (var tx = db.BeginTransaction(deferred: false))
        {
            using var create = db.CreateCommand();
            create.Transaction = tx;
            create.CommandText = $"""
                PRAGMA application_id={ApplicationId};
                PRAGMA user_version={Format};
                CREATE TABLE Meta(Single INTEGER NOT NULL PRIMARY KEY CHECK(Single=1), Id TEXT NOT NULL) STRICT;
                CREATE TABLE Accounts(
                    Account TEXT NOT NULL PRIMARY KEY,
                    Revision INTEGER NOT NULL CHECK(Revision>0),
                    Writer TEXT NOT NULL,
                    Body BLOB NOT NULL CHECK(length(Body) BETWEEN 1 AND {MaxBody}),
                    Digest BLOB NOT NULL CHECK(length(Digest)=32)
                ) STRICT;
                INSERT INTO Meta VALUES(1,$id);
                """;
            create.Parameters.AddWithValue("$id", id.ToString("N"));
            create.ExecuteNonQuery();
            tx.Commit();
        }
        return OpenExisting(path, id);
    }

    internal static SqliteCoopJournal OpenExisting(string path, Guid id)
    {
        var journal = new SqliteCoopJournal(path, id);
        using var db = journal.Connect();
        journal.ValidateStore(db, transaction: null);
        using var check = db.CreateCommand();
        check.CommandText = "PRAGMA quick_check(1);";
        if (!string.Equals(check.ExecuteScalar() as string, "ok", StringComparison.Ordinal))
            throw new IOException("The co-op journal failed a structural integrity check. It was not reset.");
        return journal;
    }

    public AccountState Read(Guid canonicalAccount)
    {
        if (canonicalAccount == Guid.Empty) return AccountState.Unavailable;
        lock (_gate)
        {
            try
            {
                using var db = Connect();
                using var tx = db.BeginTransaction(deferred: true);
                ValidateStore(db, tx);
                var (row, writer) = Load(db, tx, canonicalAccount);
                tx.Commit();
                if (writer == _writer && _seen.TryGetValue(canonicalAccount, out var own) && own.Revision == row.Revision)
                    return own;
                // New process/writer: don't present a stored live assertion as
                // fresh. Keep all evidence/same-command fences for read-only recovery.
                row = FenceStale(row);
                _seen[canonicalAccount] = row;
                return row;
            }
            catch (Exception error) when (StorageUnavailable(error)) { return AccountState.Unavailable; }
        }
    }

    public bool TrySave(Guid canonicalAccount, long expectedRevision, AccountState replacement)
    {
        if (canonicalAccount == Guid.Empty || expectedRevision < 0 || expectedRevision == long.MaxValue ||
            replacement.Revision != expectedRevision + 1 || !Valid(canonicalAccount, replacement))
            return false;
        lock (_gate)
        {
            try
            {
                using var db = Connect();
                using var tx = db.BeginTransaction(deferred: false);
                ValidateStore(db, tx);
                var (current, _) = Load(db, tx, canonicalAccount);
                if (current.Revision != expectedRevision) return false;
                var body = JsonSerializer.SerializeToUtf8Bytes(ScrubDisplay(replacement), Json);
                if (body.Length is 0 or > MaxBody) return false;
                using var command = db.CreateCommand();
                command.Transaction = tx;
                command.CommandText = expectedRevision == 0
                    ? "INSERT INTO Accounts(Account,Revision,Writer,Body,Digest) VALUES($account,$next,$writer,$body,$digest);"
                    : "UPDATE Accounts SET Revision=$next,Writer=$writer,Body=$body,Digest=$digest WHERE Account=$account AND Revision=$expected;";
                command.Parameters.AddWithValue("$account", canonicalAccount.ToString("N"));
                command.Parameters.AddWithValue("$expected", expectedRevision);
                command.Parameters.AddWithValue("$next", replacement.Revision);
                command.Parameters.AddWithValue("$writer", _writer.ToString("N"));
                command.Parameters.AddWithValue("$body", body);
                command.Parameters.AddWithValue("$digest", SHA256.HashData(body));
                if (command.ExecuteNonQuery() != 1) return false;
                tx.Commit();
                // Names are not persisted. This exact transaction can supply the
                // live display cache only after the successful SQLite COMMIT.
                _seen[canonicalAccount] = replacement;
                return true;
            }
            catch (Exception error) when (StorageUnavailable(error)) { return false; }
        }
    }

    private SqliteConnection Connect()
    {
        if (!File.Exists(_path) || (File.GetAttributes(_path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The existing co-op journal is missing or not a regular local file.");
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 2
        }.ToString());
        try
        {
            db.Open();
            using var pragma = db.CreateCommand();
            pragma.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA synchronous=EXTRA;";
            pragma.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private void ValidateStore(SqliteConnection db, SqliteTransaction? transaction)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        object? Run(string sql) { command.CommandText = sql; return command.ExecuteScalar(); }
        if (Run("PRAGMA application_id;") is not long id || id != ApplicationId ||
            Run("PRAGMA user_version;") is not long version || version != Format ||
            !string.Equals(Run("PRAGMA journal_mode;") as string, "delete", StringComparison.OrdinalIgnoreCase) ||
            Run("PRAGMA synchronous;") is not long sync || sync != 3 ||
            Run("SELECT Id FROM Meta WHERE Single=1;") as string != _id.ToString("N"))
            throw new IOException("The co-op journal identity, schema, or durability settings do not match.");
    }

    private (AccountState state, Guid writer) Load(SqliteConnection db, SqliteTransaction tx, Guid account)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        // Blob length is independently bounded before it can be read/decoded.
        command.CommandText = "SELECT Revision,Writer,length(Body),length(Digest),Body,Digest FROM Accounts WHERE Account=$account;";
        command.Parameters.AddWithValue("$account", account.ToString("N"));
        using var rows = command.ExecuteReader();
        bool seen = _seen.TryGetValue(account, out var previously);
        if (!rows.Read())
        {
            if (seen && previously!.Revision > 0) throw new IOException("Previously observed co-op journal row disappeared.");
            return (AccountState.Empty, Guid.Empty);
        }
        long revision = rows.GetInt64(0);
        if (revision <= 0 || (seen && revision < previously!.Revision) ||
            !Guid.TryParseExact(rows.GetString(1), "N", out Guid writer) || writer == Guid.Empty ||
            rows.GetInt64(2) is <= 0 or > MaxBody || rows.GetInt64(3) != 32)
            throw new IOException("Invalid or stale co-op journal row.");
        var body = (byte[])rows.GetValue(4);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(body), (byte[])rows.GetValue(5)))
            throw new IOException("Co-op journal body integrity does not match.");
        var result = JsonSerializer.Deserialize<AccountState>(body, Json);
        if (result is null || result.Revision != revision || !Valid(account, result))
            throw new IOException("Invalid co-op journal payload.");
        return (result, writer);
    }

    private static AccountState ScrubDisplay(AccountState state) => state with
    {
        Rooms = state.Rooms.ToImmutableDictionary(p => p.Key, p => p.Value with
        {
            Selection = p.Value.Selection with { TrustedRoomName = "" },
            Eligibility = p.Value.Eligibility is { } eligibility ? eligibility with { AuthorizedContextRoomName = null } : null
        }),
        Native = state.Native is { } native ? native with
        { Command = native.Command with { Selection = native.Command.Selection with { TrustedRoomName = "" } } } : null
    };

    private static AccountState FenceStale(AccountState state)
    {
        var native = state.Native is { State: LocalExecutionState.Pending or LocalExecutionState.Accepted or LocalExecutionState.Running } active
            ? active with { State = LocalExecutionState.Unknown } : state.Native;
        var dispatched = native != state.Native
            ? state.DispatchedAttempts.SetItem(native!.Command.Grant.AttemptId, LocalExecutionState.Unknown) : state.DispatchedAttempts;
        return state with
        {
            Rooms = state.Rooms.ToImmutableDictionary(p => p.Key, p => p.Value with
            {
                Online = p.Value.Online is { Status: CoopWriteOutcome.Pending or CoopWriteOutcome.Confirmed } online
                    ? online with { Status = CoopWriteOutcome.Unknown, RecheckRequired = true } : p.Value.Online,
                Eligibility = null,
                Departure = p.Value.Departure is { State: DepartureState.Accepted or DepartureState.AwaitingConfirmation or DepartureState.NormalDeparted } departure
                    ? departure with { State = DepartureState.Ambiguous, Acknowledged = false } : p.Value.Departure
            }),
            Native = native,
            DispatchedAttempts = dispatched
        };
    }

    private static bool Valid(Guid account, AccountState value)
    {
        if (value.Rooms is null || value.DispatchedAttempts is null || value.Rooms.Count > 24 || value.DispatchedAttempts.Count > 4096)
            return false;
        foreach ((Guid room, RoomState slot) in value.Rooms)
        {
            if (slot is null || !ValidSelection(account, room, slot.Selection) || slot.LastAuthoritySequence < 0 || slot.LastRosterRevision < 0)
                return false;
            if (slot.Online is { } online && (online.CommandId == Guid.Empty || !Enum.IsDefined(online.Status) ||
                online.ObservationEpoch < 0 || online.Revision < 0 ||
                online.CommandId == online.OriginalOnlineCommand ||
                online.FrozenByRideId.HasValue != online.FrozenUntil.HasValue ||
                online.FrozenByRideId is { } frozenRide && (frozenRide == Guid.Empty || online.TerminalReason != "frozen") ||
                (online.Status == CoopWriteOutcome.Confirmed && (online.Lease == Guid.Empty || online.Until == default || online.Revision <= 0))))
                return false;
            if (slot.Departure is { } departure && (departure.Command.Room != room || departure.Command.AttemptId == Guid.Empty ||
                departure.Command.ExpectedRosterRevision <= 0 || departure.Command.ExpectedAuthoritySequence <= 0 ||
                departure.ObservationEpoch < 0 || !Enum.IsDefined(departure.State) ||
                (departure.Refusal is { } refusal && !Enum.IsDefined(refusal))))
                return false;
            if (slot.HostSeats is { } host && (slot.Selection.Role != LocalRole.Main || !CoopGameSeatLedger.ValidHostState(host)))
                return false;
            if (slot.GuestRelease is { } guest && (slot.Selection.Role != LocalRole.Alternate || guest.AttemptId == Guid.Empty ||
                guest.Binding != slot.Selection.BindingGeneration || guest.DueAt == default || guest.Release is null ||
                guest.Release.AttemptId != guest.AttemptId || guest.Release.GuestSeat != slot.Selection.Seat ||
                !CoopGameSeatLedger.ValidRelease(guest.Release))) return false;
            if (slot.PresenceRide is { } ride && !ValidRide(ride)) return false;
            if (!slot.PendingOutcomeRides.IsDefaultOrEmpty && (slot.PendingOutcomeRides.Length > CoopGameSeatLedger.MaxPendingOutcomeRides ||
                slot.PendingOutcomeRides.Any(earlier => earlier is null || !ValidRide(earlier) || earlier.OutcomeReported ||
                    earlier.Ride == slot.PresenceRide?.Ride) ||
                slot.PendingOutcomeRides.Select(earlier => earlier.Ride).Distinct().Count() != slot.PendingOutcomeRides.Length)) return false;
        }
        if (value.DispatchedAttempts.Any(p => p.Key == Guid.Empty || !Enum.IsDefined(p.Value))) return false;
        if (value.Native is not { } native) return true;
        if (native.Command is not { } command || command.Grant is not { } grant) return false;
        return ValidSelection(account, grant.Room, command.Selection) &&
            value.Rooms.ContainsKey(grant.Room) && grant.Seat == command.Selection.Seat && grant.Role == command.Selection.Role &&
            command.DispatchId != Guid.Empty && grant.ClaimId != Guid.Empty && grant.LeaseId != Guid.Empty &&
            grant.AttemptId != Guid.Empty && grant.RosterRevision > 0 && grant.AuthoritySequence > 0 &&
            grant.ExpiresAt != default && native.EvidenceSequence >= 0 &&
            value.DispatchedAttempts.TryGetValue(grant.AttemptId, out var prior) && prior == native.State;

        bool ValidRide(CoopPresenceRide ride) => ride.Ride != Guid.Empty && ride.Lease != Guid.Empty &&
            ride.Execution != Guid.Empty && ride.StartedAt != default && !string.IsNullOrWhiteSpace(ride.LocalAccountId) &&
            !string.IsNullOrWhiteSpace(ride.GroupName) && value.DispatchedAttempts.ContainsKey(ride.Ride);
    }

    private static bool ValidSelection(Guid account, Guid room, CoopSelection selection) =>
        room != Guid.Empty && selection.Room == room && selection.Account == account && selection.Seat != Guid.Empty &&
        selection.BindingGeneration != Guid.Empty && selection.EntitlementGeneration != Guid.Empty &&
        Enum.IsDefined(selection.Role) && Enum.IsDefined(selection.RoomCategory) &&
        (selection.Role == LocalRole.Main) == (selection.RoomCategory == LobbyRoomCategory.Main) &&
        (selection.Role != LocalRole.Alternate || selection.AlternateEnabled);

    private static bool StorageUnavailable(Exception error) => error is SqliteException or IOException or UnauthorizedAccessException or
        JsonException or InvalidCastException or InvalidOperationException or OverflowException;
}
