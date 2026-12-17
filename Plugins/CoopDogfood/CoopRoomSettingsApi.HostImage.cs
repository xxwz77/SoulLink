using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed partial class CoopRoomSettingsApi
{
    private sealed record ImageReply(string State, Guid Ride, Guid Seat, Guid Lease, string Uid, string Digest, byte[]? Image);

    internal async Task<byte[]> HostImageAsync(object session, Guid ride, Guid seat, Guid lease,
        CoopRideMember host, byte[]? local, CancellationToken ct)
    {
        RequireCurrentSession(session);
        var cache = new CoopRoleImageStore(Path.Combine(AppIdentity.DataDir, "coop-host-images"));
        var path = cache.PathFor(host.Uid, "host", host.Seat) ?? throw new InvalidDataException();
        var cached = cache.Read(path) ?? local;
        static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
        using var request = Request(session, RoomPath + "/host-image", HttpMethod.Post);
        request.Content = JsonContent.Create(new
        {
            ride = ride.ToString("N"), seat = seat.ToString("N"), lease = lease.ToString("N"),
            known = cached == null ? "" : Digest(cached)
        });
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(192 * 1024, deadline.Token).ConfigureAwait(false);
        var reply = await response.Content.ReadFromJsonAsync<ImageReply>(deadline.Token).ConfigureAwait(false);
        RequireCurrentSession(session);
        if (reply == null || reply.Ride != ride || reply.Seat != seat || reply.Lease != lease || reply.Uid != host.Uid)
            throw new InvalidDataException("昵称截图与本车不符。");
        if (reply is { State: "cached", Image: null } && cached != null && Digest(cached) == reply.Digest) return cached;
        if (reply is not { State: "image", Image: { } png } || Digest(png) != reply.Digest || CoopRoleImage.Preview(png) == null)
            throw new InvalidDataException("房主昵称截图无效。");
        try { cache.Save(path, png, overwrite: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CoopModuleActivity.Write(null, seat, "缓存房主昵称截图", "本车使用已验证的图片", ex.GetType().Name);
        }
        return png;
    }
}

internal sealed partial class CoopRideRules
{
    internal CoopRoomSettingsApi? RoomApi { get; set; }

    private async Task<byte[]> ReadHostImageAsync(CoopRideRequest ride, Func<bool> current, CancellationToken ct)
    {
        var access = Presence ?? throw new InvalidOperationException();
        var api = RoomApi ?? throw new InvalidOperationException();
        var owner = RemoteLink.CoopOwnerSession ?? throw new InvalidOperationException();
        var host = ride.Members.Single(m => m.Position == 1);
        var own = access.AuthorizedSeats().Single(s => s.Selection.Seat == ride.Seat);
        var active = access.Host.GameSeats.ReadPresenceRide(own.Selection);
        if (active == null || active.Ride != ride.Ride || !current()) throw new OperationCanceledException();
        byte[]? local = CoopRoleBinding.Find(access, host.Uid) is { } binding ? access.ReadRoleImage(binding.Seat.Selection) : null;
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (!current() || access.Host.GameSeats.ReadPresenceRide(own.Selection)?.Execution != active.Execution)
                throw new OperationCanceledException();
            try
            {
                return await api.HostImageAsync(owner, ride.Ride, ride.Seat, active.Lease, host, local, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (attempt < 2 && !ct.IsCancellationRequested &&
                e is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        }
    }
}
