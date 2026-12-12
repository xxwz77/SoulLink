using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal sealed partial class MiyousheStore
{
    internal sealed record OverviewSignIn(int Roles, int Signed, bool Failed);

    internal Task<Dictionary<string, OverviewSignIn>?> ReadOverviewSignInsAsync(
        string[] accounts, DateTime day, bool includeDomestic, bool includeOverseas, CancellationToken cancellationToken)
        => RunAsync<Dictionary<string, OverviewSignIn>?>(db =>
        {
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT r.region,s.state
                FROM my_role r
                LEFT JOIN my_sign_log s ON s.account=r.account AND s.game_uid=r.game_uid AND s.sign_date=$day
                WHERE r.account=$account COLLATE NOCASE;
                """;
            var account = command.Parameters.AddWithValue("$account", "");
            command.Parameters.AddWithValue("$day", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            var states = new Dictionary<string, OverviewSignIn>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in accounts.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                account.Value = name;
                using var rows = command.ExecuteReader();
                int roles = 0;
                int signed = 0;
                bool failed = false;
                while (rows.Read())
                {
                    bool overseas = rows.GetString(0).StartsWith("os_", StringComparison.OrdinalIgnoreCase);
                    if (overseas ? !includeOverseas : !includeDomestic) continue;
                    roles++;
                    if (rows.IsDBNull(1)) continue;
                    if (rows.GetString(1) is "success" or "already") signed++;
                    else failed = true;
                }
                states[name] = new OverviewSignIn(roles, signed, failed);
            }
            return states;
        }, null, cancellationToken);
}
