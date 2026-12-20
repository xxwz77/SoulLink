using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace SoulLink.Services;

internal static class AccountHistoryDeletion
{
    private static readonly (string Path, string[] Tables)[] Stores =
    [
        ("run-db/run.db", ["run", "state_span", "day_span", "raw_event", "bgi_native_task_index", "bgi_ingest_progress", "run_mora_revision"]),
        ("run-db/ingest.db", ["ingest_cursor"]),
        ("game-archive.sqlite", ["archive_roles", "archive_snapshots", "archive_preferences"]),
        ("bgi-inventory.sqlite", ["inventory_scans", "inventory_protected_counts", "inventory_changes", "inventory_retention",
            "inventory_archive_state", "inventory_archive_imports", "inventory_clear_watermarks"]),
        ("miyoushe/miyoushe.db", ["my_role", "my_sign_log", "my_ledger_day", "my_ledger_month", "my_pull_log", "my_sign_task", "my_sign_batch",
            "my_mora_class", "my_mora_class_run", "my_mora_summary", "my_mora_route_income", "my_ledger_cursor",
            "my_ledger_entry", "my_ledger_entry_reconciled", "my_cred_state", "my_os_cred_state", "my_diary_revision"])
    ];

    internal static HashSet<string> FindAccountNames(string directory)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (file, tables) in Stores)
        {
            string path = Path.Combine(directory, file);
            if (!File.Exists(path)) continue;
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Mode = SqliteOpenMode.ReadOnly, DefaultTimeout = 3, Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            foreach (string table in tables)
            {
                if (!HasColumn(cmd, table, "account")) continue;
                cmd.CommandText = $"SELECT DISTINCT account FROM {table} WHERE account IS NOT NULL";
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) names.Add(reader.GetString(0));
            }
        }
        return names;
    }

    internal static List<string> Apply(string dataDirectory, string[] pending, string[] activeAccounts,
        string[]? deleteCredentials = null)
    {
        var remaining = new List<string>();
        var active = activeAccounts.Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => SessionService.BareName(name.Trim())).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var user in pending.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(user) || AccountScope.IsPrimaryUser(user)
                || active.Contains(SessionService.BareName(user.Trim())))
                continue;

            try
            {
                foreach (var (file, tables) in Stores)
                    DeleteFromDatabase(Path.Combine(dataDirectory, file), user, tables, tables.Contains("my_ledger_cursor"));
                if (deleteCredentials?.Contains(user, StringComparer.OrdinalIgnoreCase) == true)
                    MiyousheCredentialStore.RemoveAccountFiles(dataDirectory, user, activeAccounts);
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
            && HasColumn(command, "my_ledger_cursor", "generation")
            && HasColumn(command, "my_ledger_cursor", "account"))
        {
            command.CommandText = """
                DELETE FROM my_ledger_stage WHERE generation IN (
                    SELECT generation FROM my_ledger_cursor WHERE account COLLATE ACCOUNT_NAME = $user AND generation <> ''
                ) AND NOT EXISTS (
                    SELECT 1 FROM my_ledger_cursor AS other WHERE other.generation = my_ledger_stage.generation
                        AND other.account COLLATE ACCOUNT_NAME IS NOT $user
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
