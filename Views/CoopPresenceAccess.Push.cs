using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed partial class CoopPresenceAccess
{
    private sealed record AssignmentNotice(Guid Seat, Guid LeaseId, Guid RideId, bool HostInterrupted = false);
    private sealed record TerminationNotice(Guid Seat, Guid LeaseId, string TerminalReason);
    private sealed record AssignmentSnapshot(Guid Room, AssignmentNotice[]? Assignments, TerminationNotice[]? Terminations = null);
    private sealed record SignedAssignmentSnapshot(byte[]? Body, string? Signature);
    private readonly ConcurrentDictionary<Guid, AssignmentNotice> _pushedAssignments = new();
    private readonly ConcurrentDictionary<Guid, Assignment> _verifiedAssignments = new();
    private readonly ConcurrentDictionary<Guid, TerminationNotice> _pushedTerminations = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _assignmentGates = new();
    private readonly Dictionary<Guid, Task> _pushWork = new();
    private Task _assignmentStream = Task.CompletedTask;
    private volatile bool _assignmentStreamReady;

    private async Task WatchAssignmentsAsync(CancellationToken ct)
    {
        bool errorReported = false;
        while (ClientAccessAllowed && !ct.IsCancellationRequested && RemoteLink.CoopOwnerSession != null)
        {
            try
            {
                string origin = Origin;
                using var reply = await SendOwnerAsync(origin, "owner-seats", null, ct,
                    readStream: (response, signature, session, token) =>
                        ReceiveAssignmentsAsync(response, signature, origin, session, token)).ConfigureAwait(false);
                if (!reply.IsSuccessStatusCode || reply.Content.Headers.ContentType?.MediaType != "text/event-stream")
                    throw new HttpRequestException("The co-op service did not establish an assignment stream.");
                errorReported = false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception error) when (error is IOException or JsonException or HttpRequestException or
                InvalidOperationException or OperationCanceledException or System.Security.Cryptography.CryptographicException)
            {
                if (!errorReported)
                    ApplicationLog.Write("app", $"feature=coop_presence phase=assignment_stream error={error.GetType().Name}");
                errorReported = true;
            }
            finally { _assignmentStreamReady = false; }

            try { await Task.Delay(TimeSpan.FromSeconds(3), _clock, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }

    private async Task ReceiveAssignmentsAsync(HttpResponseMessage response, byte[] challenge, string origin,
        object session, CancellationToken ct)
    {
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false));
        while (ClientAccessAllowed && !ct.IsCancellationRequested && origin == Origin && session == RemoteLink.CoopOwnerSession)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(24));
            string? line = await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false);
            if (line is null || !ClientAccessAllowed || origin != Origin || session != RemoteLink.CoopOwnerSession) break;
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            if (line.Length > 68000) throw new InvalidDataException("The co-op assignment snapshot is too large.");
            var envelope = JsonSerializer.Deserialize<SignedAssignmentSnapshot>(line.AsSpan(6), JsonSerializerOptions.Web);
            if (envelope is not { Body: { } body, Signature: { } signature } ||
                !CoopPresenceResponse.Verify(_responseKey, RoomId, "owner-seats", 200, challenge, body, signature))
                throw new InvalidDataException("The co-op assignment snapshot could not be verified.");
            var snapshot = JsonSerializer.Deserialize<AssignmentSnapshot>(body, JsonSerializerOptions.Web);
            if (snapshot?.Room != RoomId || snapshot.Assignments is not { Length: <= 128 } notices ||
                notices.Any(item => item == null || item.Seat == Guid.Empty || item.LeaseId == Guid.Empty || item.RideId == Guid.Empty) ||
                notices.DistinctBy(item => item.Seat).Count() != notices.Length)
                throw new InvalidDataException("The co-op assignment snapshot is invalid.");

            var terminations = snapshot.Terminations ?? [];
            if (terminations.Length > 128 || terminations.Any(item => item == null ||
                item.Seat == Guid.Empty || item.LeaseId == Guid.Empty ||
                item.TerminalReason is not ("admin-offline" or "frozen" or "host-interrupted")) ||
                terminations.DistinctBy(item => item.Seat).Count() != terminations.Length)
                throw new InvalidDataException("The co-op termination snapshot is invalid.");

            ApplyAssignmentSnapshot(notices, terminations);
        }
        if (!ClientAccessAllowed || origin != Origin || session != RemoteLink.CoopOwnerSession)
        {
            _pushedAssignments.Clear();
            _verifiedAssignments.Clear();
            _pushedTerminations.Clear();
        }
    }

    private void ApplyAssignmentSnapshot(AssignmentNotice[] notices, TerminationNotice[] terminations)
    {
        var local = AuthorizedSeats().Select(item => item.Selection)
            .ToDictionary(selection => selection.Seat);
        var existing = notices.Where(notice => local.ContainsKey(notice.Seat)).ToDictionary(notice => notice.Seat);
        lock (_gate)
        {
            if (_heartbeatStopped || _rideRulesSuspended || !ClientAccessAllowed) return;
            var localTerminations = terminations.Where(notice => local.ContainsKey(notice.Seat)).ToDictionary(notice => notice.Seat);
            foreach (var seat in _pushedTerminations.Keys.Where(seat => !localTerminations.ContainsKey(seat)))
                _pushedTerminations.TryRemove(seat, out _);
            foreach (var notice in localTerminations.Values)
            {
                bool changed = !_pushedTerminations.TryGetValue(notice.Seat, out var previous) || notice != previous;
                _pushedTerminations[notice.Seat] = notice;
                if (changed && ReadSlot(local[notice.Seat])?.Online?.Lease == notice.LeaseId)
                    _pushWork[notice.Seat] = Task.Run(() => MaintainAssignmentAsync(local[notice.Seat], _heartbeatLife.Token, pushed: true));
            }
            foreach (var seat in _pushedAssignments.Keys.Where(seat => !existing.ContainsKey(seat)))
            {
                _pushedAssignments.TryRemove(seat, out _);
                _verifiedAssignments.TryRemove(seat, out _);
                if (local.TryGetValue(seat, out var released))
                    _pushWork[seat] = Task.Run(() => MaintainAssignmentAsync(released, _heartbeatLife.Token, pushed: true));
            }
            foreach (var notice in existing.Values)
            {
                bool interruptionChanged = notice.HostInterrupted &&
                    (!_pushedAssignments.TryGetValue(notice.Seat, out var previous) || !previous.HostInterrupted ||
                        previous.RideId != notice.RideId);
                _pushedAssignments[notice.Seat] = notice;
                if (!interruptionChanged && (_pushWork.TryGetValue(notice.Seat, out var pending) && !pending.IsCompleted ||
                    _verifiedAssignments.TryGetValue(notice.Seat, out var verified) && verified.RideId == notice.RideId &&
                    verified.LeaseId == notice.LeaseId)) continue;
                var selection = local[notice.Seat];
                _pushWork[notice.Seat] = Task.Run(() => MaintainAssignmentAsync(selection, _heartbeatLife.Token, pushed: true));
            }
            _assignmentStreamReady = true;
        }
    }
}
