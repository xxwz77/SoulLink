using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Views;

namespace SoulLink.Services;

internal sealed record CoopRideRequest(string AccountId, string Group, Guid Ride, Guid Seat,
    IReadOnlyList<CoopRideMember> Members, long? AssignmentDelayMs, Action MarkDispatched)
{
    // Optional so modules using the original constructor continue to load.
    public Action<string>? ReportGuestFailure { get; init; }
}

internal interface ICoopRideRules
{
    bool ProvidesAlternateLaunch(string group) => false;
    // Modules may keep a dispatched local task alive after the lobby ends its lease.
    // This signal is for local continuations only. It never changes a signed receipt.
    bool PreserveHostGroupOnFailure => false;
    bool LocalGroupCompleted(CoopSelection selection, CoopPresenceRide ride) => false;
    Task<bool> LaunchAsync(CoopRideRequest ride, Func<bool> current, CancellationToken ct);
    Task ObserveSeatAsync(ICoopSeatObservation seat, CancellationToken ct);
    Task CompleteReleasedSeatAsync(ICoopReleasedSeat seat, CancellationToken ct);
}

internal interface ICoopScheduledSessionRules
{
    Task<int?> PrepareScheduledSessionAsync(string accountId, Guid seat, Func<bool> current, CancellationToken ct);
}

internal sealed record CoopMainRoleWindow(TimeOnly Start, TimeOnly Switch, Guid Generation = default)
{
    internal bool IsValid => Start != Switch;

    internal LocalRole RoleAt(DateTime localTime)
    {
        var time = TimeOnly.FromDateTime(localTime);
        bool guest = Start < Switch ? time >= Start && time < Switch : time >= Start || time < Switch;
        return guest ? LocalRole.Alternate : LocalRole.Main;
    }

    internal DateTime CurrentHostPhaseStart(DateTime localTime)
    {
        var switchToday = localTime.Date.Add(Switch.ToTimeSpan());
        return switchToday <= localTime ? switchToday : switchToday.AddDays(-1);
    }

    internal DateOnly Cycle(DateTime localTime) => DateOnly.FromDateTime(
        TimeOnly.FromDateTime(localTime) >= Start ? localTime : localTime.AddDays(-1));

    internal bool AllowsJoin(DateTime localTime, bool guestConfirmed, bool stopped, bool manual)
        => (!stopped || manual) && (RoleAt(localTime) == LocalRole.Alternate || guestConfirmed);
}

internal interface ICoopMainRoleWindowSource
{
    bool HoldRoleWindowAfterRide(CoopPresenceAccess access, CoopSelection selection, CoopPresenceRide ride) => false;
    CoopMainRoleWindow? RoleWindow(CoopMainOnlineKey key, string accountId);
    bool GuestCycleConfirmed(CoopMainOnlineKey key, string accountId, CoopMainRoleWindow window, DateOnly cycle);
    void ConfirmGuestCycle(CoopMainOnlineKey key, string accountId, CoopMainRoleWindow window, DateOnly cycle);
}

internal interface ICoopSeatObservation
{
    Guid RideId => Guid.Empty;
    Guid SeatId => Guid.Empty;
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
    Guid RideId => Guid.Empty;
    Guid SeatId => Guid.Empty;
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
