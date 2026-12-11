using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;

namespace SoulLink.Views;

internal sealed record CoopWaitRoomSeat(string Label, CoopSelection Selection)
{
    public override string ToString() => Label;
}

internal interface ICoopWaitRoomAccess
{
    Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;
    Task EnsureFreshAsync(CancellationToken ct) => AuthorizedSeats().Count == 0 ? RefreshAsync(ct) : Task.CompletedTask;
    IReadOnlyList<CoopWaitRoomSeat> AuthorizedSeats();
    bool IsAuthorized(CoopSelection selection);
    NativeCoopHost Host { get; }
}

internal static class CoopRoomJournal
{
    internal static INativeCoopJournal OpenJournal(string dataRoot)
    {
        string path = Path.Combine(dataRoot, "coop-wait-room");
        Directory.CreateDirectory(path);
        string idPath = Path.Combine(path, "journal.id");
        string dbPath = Path.Combine(path, "journal.sqlite");
        if (File.Exists(idPath))
        {
            string stored = File.ReadAllText(idPath);
            if (!Guid.TryParseExact(stored, "N", out var existing))
                throw new IOException("Invalid co-op journal identity.");
            return SqliteCoopJournal.OpenExisting(dbPath, existing);
        }

        var id = Guid.NewGuid();
        var created = SqliteCoopJournal.CreateNew(dbPath, id);
        using var marker = new FileStream(idPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        marker.Write(System.Text.Encoding.ASCII.GetBytes(id.ToString("N")));
        marker.Flush(flushToDisk: true);
        return created;
    }
}
