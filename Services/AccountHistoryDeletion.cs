using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace SoulLink.Services;

internal static class AccountHistoryDeletion
{
    internal static List<string> Apply(string dataDirectory, string[] pending, string[] activeAccounts)
    {
        var remaining = new List<string>();
        foreach (var user in pending.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(user) || activeAccounts.Contains(user, StringComparer.OrdinalIgnoreCase))
                continue;

            try
            {
                DeleteFromDatabase(Path.Combine(dataDirectory, "run-db", "run.db"), user,
                    ["run", "state_span", "day_span", "raw_event", "bgi_native_task_index", "bgi_ingest_progress", "run_mora_revision"]);
                DeleteFromDatabase(Path.Combine(dataDirectory, "run-db", "ingest.db"), user, ["ingest_cursor"]);
                DeleteFromDatabase(Path.Combine(dataDirectory, "bgi-inventory.sqlite"), user,
                    ["inventory_scans", "inventory_protected_counts", "inventory_changes", "inventory_retention",
                     "inventory_archive_state", "inventory_archive_imports", "inventory_clear_watermarks"]);
                DeleteFromDatabase(Path.Combine(dataDirectory, "miyoushe", "miyoushe.db"), user,
                    ["my_role", "my_sign_log", "my_ledger_day", "my_ledger_month", "my_pull_log", "my_sign_task", "my_sign_batch",
                     "my_mora_class", "my_mora_class_run", "my_mora_summary", "my_mora_route_income", "my_ledger_cursor",
                     "my_ledger_entry", "my_ledger_entry_reconciled", "my_diary_revision"], removeLedgerStage: true);
                LogBus.Info("已清理移除账号的本机历史", user);
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                remaining.Add(user);
                App.AppendErrorLog("AccountHistoryDeletion", ex);
                LogBus.Warn("移除账号的历史暂未清理完整", user + " 将在下次启动时继续清理");
            }
        }
        return remaining;
    }

    private static void DeleteFromDatabase(string path, string user, string[] accountTables, bool removeLedgerStage = false)
    {
        if (!File.Exists(path)) return;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWrite, ForeignKeys = true, DefaultTimeout = 3, Pooling = false
        }.ToString());
        db.Open();
        db.CreateCollation("ACCOUNT_NAME", StringComparer.OrdinalIgnoreCase.Compare);
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$user", user);

        if (removeLedgerStage && HasColumn(command, "my_ledger_stage", "generation")
            && HasColumn(command, "my_ledger_cursor", "generation"))
        {
            command.CommandText = """
                DELETE FROM my_ledger_stage WHERE generation IN (
                    SELECT generation FROM my_ledger_cursor WHERE account COLLATE ACCOUNT_NAME = $user AND generation <> ''
                );
                """;
            command.ExecuteNonQuery();
        }

        foreach (var table in accountTables)
        {
            if (!HasColumn(command, table, "account")) continue;
            command.CommandText = $"DELETE FROM {table} WHERE account COLLATE ACCOUNT_NAME = $user";
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static bool HasColumn(SqliteCommand command, string table, string column)
    {
        command.CommandText = $"PRAGMA table_info({table})";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            if (reader.GetString(1) == column) return true;
        return false;
    }
}
