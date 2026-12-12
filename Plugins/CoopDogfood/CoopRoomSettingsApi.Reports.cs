using System;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed partial class CoopRoomSettingsApi
{
    internal Task ReportRideAsync(object session, Guid rideId, Guid responsibleSeat, CancellationToken ct)
    {
        if (rideId == Guid.Empty || responsibleSeat == Guid.Empty) throw new ArgumentException("车次或被举报成员无效。");
        return SendForOkAsync(session, "/api/remote/coop/report", new { rideId, responsibleSeat }, ct);
    }

}
