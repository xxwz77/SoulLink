using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace SoulLink.Services;

internal sealed partial class MiyousheStore
{
    internal Task<int> StageLedgerPageAsync(MiyousheLedgerCursor cursor, MiyousheLedgerPage page, CancellationToken ct)
        => RunAsync(db =>
        {
            using var tx = db.BeginTransaction();
            using var cmd = LedgerScopeCommand(db, cursor.Scope);
            cmd.Transaction = tx;
            Add(cmd, "$generation", cursor.Generation);
            Add(cmd, "$page", cursor.Page);
            Add(cmd, "$state", cursor.StateJson);
            if (cursor.Page == 1)
            {
                cmd.CommandText = @"DELETE FROM my_ledger_stage WHERE generation=(SELECT generation FROM my_ledger_cursor
                    WHERE account=$a AND game_uid=$uid AND year_month=$month AND kind=$kind);
                    INSERT INTO my_ledger_cursor(account,game_uid,region,year_month,kind,window_start_ms,window_end_ms,page,state_json,generation)
                    VALUES($a,$uid,$r,$month,$kind,$lo,$hi,$page,$state,$generation)
                    ON CONFLICT(account,game_uid,year_month,kind) DO UPDATE SET
                    region=excluded.region,window_start_ms=excluded.window_start_ms,window_end_ms=excluded.window_end_ms,
                    page=excluded.page,state_json=excluded.state_json,generation=excluded.generation;";
                cmd.ExecuteNonQuery();
            }
            else
            {
                cmd.CommandText = "UPDATE my_ledger_cursor SET page=$page,state_json=$state WHERE " + LedgerScopeFilter +
                    " AND generation=$generation AND page=$page-1";
                if (cmd.ExecuteNonQuery() != 1) return -1;
            }
            cmd.CommandText = "INSERT INTO my_ledger_stage(generation,page,raw_list,fetched_at_ms) VALUES($generation,$page,$raw,$at)";
            Add(cmd, "$raw", page.RawList);
            Add(cmd, "$at", page.FetchedAtMs);
            cmd.ExecuteNonQuery();
            tx.Commit();
            return 0;
        }, -1, ct);

    internal Task<int> ClearLedgerStageAsync(MiyousheLedgerCursor cursor, CancellationToken ct)
        => RunAsync(db =>
        {
            using var tx = db.BeginTransaction();
            ClearLedgerStage(db, tx, cursor);
            tx.Commit();
            return 0;
        }, -1, ct);

    private static void ClearLedgerStage(SqliteConnection db, SqliteTransaction tx, MiyousheLedgerCursor cursor)
    {
        using var cmd = LedgerScopeCommand(db, cursor.Scope);
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM my_ledger_cursor WHERE " + LedgerScopeFilter + " AND generation=$generation;" +
            "DELETE FROM my_ledger_stage WHERE generation=$generation;";
        Add(cmd, "$generation", cursor.Generation);
        cmd.ExecuteNonQuery();
    }

    internal Task<List<MiyousheLedgerPage>?> ReadLedgerStageAsync(MiyousheLedgerCursor cursor, CancellationToken ct)
        => RunAsync<List<MiyousheLedgerPage>?>(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT page,raw_list,fetched_at_ms FROM my_ledger_stage WHERE generation=$generation ORDER BY page";
            Add(cmd, "$generation", cursor.Generation);
            using var reader = cmd.ExecuteReader();
            var pages = new List<MiyousheLedgerPage>();
            while (reader.Read())
            {
                if (reader.GetInt32(0) != pages.Count + 1) return null;
                pages.Add(new(reader.GetString(1), reader.GetInt64(2)));
            }
            return pages.Count == cursor.Page ? pages : null;
        }, null, ct);

    private sealed record SavedReceipt(long Id, bool Confirmed);
    private readonly record struct ReceiptIdentity(long? Time, int ActionId, string RawHash);

    private static ReceiptIdentity Identity(MiyousheLedgerEntry row)
        => new(row.TsMs, row.ActionId, CanonicalHash(row.RawJson));

    internal Task<bool?> LedgerSnapshotWouldReconcileAsync(MiyousheLedgerScope scope,
        IReadOnlyList<MiyousheLedgerEntry> entries, CancellationToken ct)
        => RunAsync<bool?>(db =>
        {
            var existing = ReadExistingReceipts(db, null, scope);
            return entries.GroupBy(Identity).Any(group =>
                existing.TryGetValue(group.Key, out var receipts) && receipts.Count > group.Count());
        }, null, ct);

    internal Task<int> CommitLedgerSnapshotAsync(MiyousheLedgerCursor cursor, IReadOnlyList<MiyousheLedgerEntry> entries,
        IReadOnlyList<MiyousheLedgerDay> days, bool verifiedReconciliation, CancellationToken ct)
        => RunAsync(db =>
        {
            using var tx = db.BeginTransaction();
            using var cmd = LedgerScopeCommand(db, cursor.Scope);
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM my_ledger_cursor WHERE " + LedgerScopeFilter +
                " AND generation=$generation AND page=$page)";
            Add(cmd, "$generation", cursor.Generation);
            Add(cmd, "$page", cursor.Page);
            if (Convert.ToInt64(cmd.ExecuteScalar()) != 1) return -1;

            var existing = ReadExistingReceipts(db, tx, cursor.Scope);
            int inserted = 0;
            foreach (var group in entries.GroupBy(Identity))
            {
                existing.TryGetValue(group.Key, out var received);
                int index = 0;
                foreach (var row in group)
                {
                    if (received == null || index >= received.Count)
                        inserted += InsertLedgerEntry(db, tx, row, confirmed: true);
                    else if (!received[index].Confirmed)
                        ConfirmReceipt(db, tx, received[index].Id);
                    index++;
                }
                // A missing identity may reflect upstream retention. Only correct occurrences independently
                // observed fewer times in a complete second read, with the original row kept for audit.
                if (verifiedReconciliation && received != null)
                    for (int i = index; i < received.Count; i++)
                        ArchiveReceipt(db, tx, received[i].Id, cursor.Generation);
            }
            SaveLedgerDays(db, tx, days);
            ClearLedgerStage(db, tx, cursor);
            tx.Commit();
            return inserted;
        }, -1, ct);

    private static Dictionary<ReceiptIdentity, List<SavedReceipt>> ReadExistingReceipts(SqliteConnection db,
        SqliteTransaction? tx, MiyousheLedgerScope scope)
    {
        using var cmd = LedgerScopeCommand(db, scope);
        cmd.Transaction = tx;
        cmd.CommandText = @"SELECT id,ts_ms,action_id,raw_json,pull_confirmed FROM my_ledger_entry
            WHERE account=$a AND game_uid=$uid AND region=$r AND year_month=$month AND kind=$kind
            AND ts_ms >= $lo AND ts_ms < $hi AND source='ys_ledger/monthDetail'
            ORDER BY id";
        using var reader = cmd.ExecuteReader();
        var existing = new Dictionary<ReceiptIdentity, List<SavedReceipt>>();
        while (reader.Read())
        {
            var key = new ReceiptIdentity(reader.GetInt64(1), reader.GetInt32(2), CanonicalHash(reader.GetString(3)));
            if (!existing.TryGetValue(key, out var receipts)) existing[key] = receipts = [];
            receipts.Add(new(reader.GetInt64(0), reader.GetBoolean(4)));
        }
        return existing;
    }

    private static void ConfirmReceipt(SqliteConnection db, SqliteTransaction tx, long id)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE my_ledger_entry SET pull_confirmed=1 WHERE id=$id";
        Add(cmd, "$id", id);
        cmd.ExecuteNonQuery();
    }

    private static void ArchiveReceipt(SqliteConnection db, SqliteTransaction tx, long id, string generation)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO my_ledger_entry_reconciled SELECT id," + LedgerEntryColumns +
            ",$at,$generation FROM my_ledger_entry WHERE id=$id;" +
            "DELETE FROM my_mora_route_income WHERE entry_rowid=$id;" +
            "DELETE FROM my_ledger_entry WHERE id=$id;";
        Add(cmd, "$id", id);
        Add(cmd, "$at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Add(cmd, "$generation", generation);
        cmd.ExecuteNonQuery();
    }

    private static string CanonicalHash(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            return CanonicalLedgerHash(doc.RootElement);
        }
        catch (JsonException)
        {
            return rawJson;
        }
    }

    internal static string CanonicalLedgerHash(JsonElement element)
    {
        using var data = new MemoryStream();
        using (var json = new Utf8JsonWriter(data)) WriteCanonicalLedgerJson(json, element);
        return Convert.ToHexString(SHA256.HashData(data.GetBuffer().AsSpan(0, (int)data.Length)));
    }

    private static void WriteCanonicalLedgerJson(Utf8JsonWriter json, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                json.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(item => item.Name, StringComparer.Ordinal))
                {
                    json.WritePropertyName(property.Name);
                    WriteCanonicalLedgerJson(json, property.Value);
                }
                json.WriteEndObject();
                break;
            case JsonValueKind.Array:
                json.WriteStartArray();
                foreach (var item in element.EnumerateArray()) WriteCanonicalLedgerJson(json, item);
                json.WriteEndArray();
                break;
            case JsonValueKind.String:
                json.WriteStringValue(element.GetString());
                break;
            default:
                element.WriteTo(json);
                break;
        }
    }
}
