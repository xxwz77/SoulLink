using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed partial class CoopPresenceAccess
{
    internal string? ReadModerationReason(CoopSelection selection)
    {
        var reason = ReadSlot(selection)?.Online?.TerminalReason;
        return reason is "admin-offline" or "frozen" ? reason : null;
    }

    private bool AutomaticOnlineStopped(CoopSelection selection, Profile profile)
    {
        if (ReadSlot(selection)?.Online is not { TerminalAt: { } ended } online ||
            online.TerminalReason is not ("admin-offline" or "frozen" or "host-interrupted")) return false;
        var now = _clock.GetLocalNow();
        var localEnd = TimeZoneInfo.ConvertTime(ended, _clock.LocalTimeZone).DateTime;
        if (RoleWindow(profile) is { } window)
            return window.Cycle(localEnd) == window.Cycle(now.DateTime);
        if (!profile.Main && AlternateSettings(selection, profile) is { Enabled: true } settings)
            return settings.ScheduledDay(now.DateTime) is { } day && settings.ScheduledDay(localEnd) == day;
        return DogfoodRecordReader.CurrentBusinessDay(localEnd) == DogfoodRecordReader.CurrentBusinessDay(now.DateTime);
    }

    private async Task<bool> ReconcilePushedTerminationAsync(CoopSelection selection, CancellationToken ct)
    {
        if (!_pushedTerminations.TryGetValue(selection.Seat, out var notice) ||
            ReadSlot(selection)?.Online is not { } online || online.Lease != notice.LeaseId) return false;
        var gate = WriteGate(selection);
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false)) return true;
        try
        {
            bool Current() => !ct.IsCancellationRequested && IsAuthorized(selection) &&
                _pushedTerminations.TryGetValue(selection.Seat, out var latest) && latest == notice &&
                ReadSlot(selection)?.Online is { } pending && pending.CommandId == online.CommandId && pending.Lease == notice.LeaseId;
            if (!Current()) return false;
            await Host.ReconcileOnlineAsync(selection, online.CommandId, Current, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return true; }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or
            CryptographicException or UnauthorizedAccessException or OperationCanceledException)
        {
            ApplicationLog.Write("app", $"feature=coop_presence seat={selection.Seat:N} phase=termination_readback error={error.GetType().Name}");
            return true;
        }
        finally { gate.Release(); }
    }
}
