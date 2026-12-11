using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Views;

namespace SoulLink.Services;

internal sealed record CoopRideRequest(string AccountId, string Group, Guid Ride, Guid Seat,
    IReadOnlyList<CoopRideMember> Members, long? AssignmentDelayMs, Action MarkDispatched);

internal interface ICoopRideRules
{
    Task<bool> LaunchAsync(CoopRideRequest ride, Func<bool> current, CancellationToken ct);
    Task ObserveSeatAsync(ICoopSeatObservation seat, CancellationToken ct);
    Task CompleteReleasedSeatAsync(ICoopReleasedSeat seat, CancellationToken ct);
}

internal interface ICoopSeatObservation
{
    bool IsHost { get; }
    bool HostInterrupted { get; }
    bool HostRuntimeEnded { get; }
    bool CloseAfterPositioned { get; }
    Task<BgiCoopSeatEvidence> ReadAsync(CancellationToken ct);
    Task<bool> ReportAsync(string observation, int? position, CancellationToken ct);
    Task CloseBetterGiAsync(long groupStartedAtMs, CancellationToken ct);
    Task<bool> IsHoldingTimeoutDueAsync(TimeSpan minimumRideAge, CancellationToken ct);
    Task<bool> CloseGameAsync(CancellationToken ct);
}

internal enum CoopReleasedSeatState { Waiting, Ready, Joined, JoinRejected, Closed }

internal interface ICoopReleasedSeat
{
    bool IsCurrent { get; }
    bool IsMain { get; }
    CoopAlternateScheduleSettings Settings { get; }
    DateTime LocalNow { get; }
    Task<CoopReleasedSeatState> ReconcileAsync(CancellationToken ct);
    Task<bool> JoinAsync(Func<bool> authorized, CancellationToken ct);
    Task FinishOfflineAsync(CancellationToken ct);
    void RememberRequeue();
    void Close();
}
