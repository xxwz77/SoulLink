using System;
using System.Globalization;
using System.IO;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed partial class CoopRoomSettingsApi
{
    internal sealed record MaintenanceState(long? StartsAt, [property: JsonRequired] bool Active,
        long ServerNow, [property: JsonRequired] long Revision)
    {
        private const string Format = "yyyy-MM-dd HH:mm";
        private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
        private readonly long _received = Environment.TickCount64;
        // A local clock set to the wrong zone or date must not drive a global shutdown.
        internal long EstimatedNow => ServerNow + (Environment.TickCount64 - _received) / 1000;
        internal bool IsValid => Revision >= 0 && ServerNow is > 0 and <= 253402268399 &&
            (StartsAt == null ? !Active : StartsAt is > 0 and <= 253402271999 && (Active || StartsAt > ServerNow));
        internal static string Display(long seconds) =>
            DateTimeOffset.FromUnixTimeSeconds(seconds).ToOffset(Beijing).ToString(Format, CultureInfo.InvariantCulture);
        internal string Notice => StartsAt is not long start ? "" : Active
            ? "联机维护中 · 暂停新上线和发车，已发车的队伍继续跑完，等待管理员解除。"
            : $"北京时间 {Display(start)} 起，在线未发车的角色下线，已发车的队伍继续跑完。";

        internal long? ParseFuture(string value)
        {
            if (Active || !DateTime.TryParseExact(value.Trim(), Format, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) || date.Year < 1970) return null;
            var time = new DateTimeOffset(date, Beijing).ToUnixTimeSeconds();
            return time > EstimatedNow && Display(time) == value.Trim() ? time : null;
        }
    }

    internal async Task<MaintenanceState> MaintenanceAsync(object session, CancellationToken ct,
        MaintenanceState? previous = null, string? action = null, long? startsAt = null)
    {
        var state = await ReadManagementAsync<MaintenanceState>(session, AdminPath + "maintenance", ct,
            previous == null ? null : new { action, startsAt, previous.Revision }).ConfigureAwait(false);
        if (!state.IsValid || previous != null && (state.Revision <= previous.Revision || action switch
            {
                "clear" => state.StartsAt != null,
                "block" => !state.Active,
                "schedule" => state.StartsAt != startsAt,
                _ => true
            }))
            throw new InvalidDataException("无法核对联机维护状态。");
        return state;
    }
}
