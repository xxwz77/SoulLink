using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed partial class CoopPresenceAccess
{
    private static readonly TimeSpan GainSyncInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan GainBindingGap = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan GainCatchUpWindow = TimeSpan.FromDays(2);
    private readonly ConcurrentDictionary<Guid, GainProgress> _gainProgress = new();
    private Task _gainWork = Task.CompletedTask;
    private DateTimeOffset _gainAt;

    private sealed record GainBinding(object OwnerSession, string Origin, string Uid, Guid Generation, Account Account, string Install);
    private sealed record GainReceipt(bool Ok, Guid Room, Guid Seat, int Count, int Conflicts);
    private sealed class GainProgress(GainBinding binding, DateTimeOffset now)
    {
        internal readonly GainBinding Binding = binding;
        internal readonly DateTimeOffset ObservedFrom = now;
        internal readonly HashSet<RunRecordStore.CoopDogfoodGain> Published = [];
        internal long AfterMs = now.ToUnixTimeMilliseconds();
        internal string AfterMode = "";
        internal DateTimeOffset LastSeen = now;
    }

    private void QueueGainSync()
    {
        var now = _clock.GetUtcNow();
        if (!_gainWork.IsCompleted || now < _gainAt) return;
        _gainAt = now + GainSyncInterval;
        var ct = _heartbeatLife.Token;
        _gainWork = Task.Run(() => PublishGainsAsync(ct));
    }

    private Task PublishGainsAsync(CancellationToken ct)
    {
        var owner = RemoteLink.CoopOwnerSession;
        if (owner == null)
        {
            _gainProgress.Clear();
            return Task.CompletedTask;
        }
        var seats = ConfiguredSeats();
        var targets = seats.Select(item => item.Selection).ToArray();
        foreach (var removed in _gainProgress.Keys.Where(id => !targets.Any(target => target.Seat == id)))
            _gainProgress.TryRemove(removed, out _);
        return Parallel.ForEachAsync(targets, ct, async (selection, token) =>
        {
            try { await PublishGainsAsync(selection, owner, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested || !ReferenceEquals(owner, RemoteLink.CoopOwnerSession)) { }
            catch (Exception error) when (error is IOException or HttpRequestException or JsonException or CryptographicException or
                UnauthorizedAccessException or InvalidOperationException or ArgumentException or OperationCanceledException)
            {
                ApplicationLog.Write("app", $"feature=coop_presence phase=gain_sync error={error.GetType().Name}");
            }
        });
    }

    private async Task PublishGainsAsync(CoopSelection selection, object owner, CancellationToken ct)
    {
        if (Find(selection) is not { } profile || ReadGainBinding(profile, owner) is not { } binding)
        {
            _gainProgress.TryRemove(selection.Seat, out _);
            return;
        }
        var now = _clock.GetUtcNow();
        var progress = _gainProgress.GetOrAdd(selection.Seat, _ => new(binding, now));
        // Data Center runs have no per-event UID. Only publish runs started inside an observed, continuous role binding.
        if (progress.Binding != binding || now < progress.LastSeen || now - progress.LastSeen > GainBindingGap)
            _gainProgress[selection.Seat] = progress = new(binding, now);
        progress.LastSeen = now;
        bool Current() => !ct.IsCancellationRequested && ReferenceEquals(owner, RemoteLink.CoopOwnerSession)
            && Find(selection) is { } current && ReadGainBinding(current, owner) == binding;

        long observedFrom = progress.ObservedFrom.ToUnixTimeMilliseconds();
        long recent = Math.Max(observedFrom, (now - GainCatchUpWindow).ToUnixTimeMilliseconds());
        string recordAccount = LanAgentLogs.RecordAccountFor(binding.Account);
        for (int page = 0; page < 4 && Current(); page++)
        {
            var records = await RunRecordStore.ReadCoopDogfoodGainsAsync(recordAccount, observedFrom, progress.AfterMs,
                progress.AfterMode, now.ToUnixTimeMilliseconds(), ct).ConfigureAwait(false);
            if (records == null || !Current()) return;
            var newRecords = records.Where(record => !progress.Published.Contains(record)).ToArray();
            if (newRecords.Length > 0)
            {
                using var reply = await SendAsync(profile, "report-gains", Guid.NewGuid(), null, ct, gains: newRecords,
                    gainCurrent: Current).ConfigureAwait(false);
                var receipt = reply.IsSuccessStatusCode ? await reply.Content.ReadFromJsonAsync<GainReceipt>(ct).ConfigureAwait(false) : null;
                if (!Current() || receipt is not { Ok: true } || receipt.Room != RoomId || receipt.Seat != selection.Seat ||
                    receipt.Count != newRecords.Length || receipt.Conflicts < 0 || receipt.Conflicts > receipt.Count) return;
                progress.Published.UnionWith(newRecords);
                if (receipt.Conflicts > 0)
                    ApplicationLog.Write("app", $"feature=coop_presence phase=gain_sync conflicting_facts={receipt.Conflicts}");
            }
            if (records.Count < 32)
            {
                progress.AfterMs = recent;
                progress.AfterMode = "";
                progress.Published.RemoveWhere(gain => gain.CompletedAtMs < recent);
                return;
            }
            progress.AfterMs = records[^1].CompletedAtMs;
            progress.AfterMode = records[^1].Mode;
        }
    }

    private GainBinding? ReadGainBinding(Profile profile, object owner)
    {
        if (profile.Origin != Origin || !ReferenceEquals(owner, RemoteLink.CoopOwnerSession) ||
            string.IsNullOrEmpty(profile.LocalAccountId) || !ValidUid(profile.Uid)) return null;
        Profile[] profiles;
        lock (_gate) profiles = _profiles.Where(candidate => candidate.Origin == profile.Origin).ToArray();
        if (profiles.Count(candidate => candidate.LocalAccountId == profile.LocalAccountId) != 1) return null;
        var accounts = AccountScope.Accounts().Where(AccountScope.UsesLocalDelivery).ToArray();
        var account = accounts.FirstOrDefault(candidate => candidate.Id == profile.LocalAccountId);
        if (account == null) return null;
        string uid = MiyousheService.GetDefaultRole(account.UserName);
        if (uid.Length > 0 && uid != profile.Uid) return null;
        string install = DogfoodRecordReader.InstallDirectory(BgiPathResolver.GetPath(account.UserName));
        if (install.Length == 0 || accounts.Any(candidate => candidate.Id != account.Id &&
            string.Equals(install, DogfoodRecordReader.InstallDirectory(BgiPathResolver.GetPath(candidate.UserName)), StringComparison.OrdinalIgnoreCase)))
            return null;
        return new(owner, profile.Origin, profile.Uid, RoleGeneration(profile), account, install);
    }

    private static string GainDigest(IEnumerable<RunRecordStore.CoopDogfoodGain> gains)
    {
        string material = string.Join("\n", gains.Select(gain => string.Create(CultureInfo.InvariantCulture,
            $"{gain.CompletedAtMs}:{gain.Mode}:{gain.Experience}:{gain.Mora}")));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(material)));
    }
}
