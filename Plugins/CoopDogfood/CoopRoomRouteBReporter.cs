using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Services;
using SoulLink.Views;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class CoopRoomRouteBReporter : IAsyncDisposable
{
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private readonly Lock _gate = new();
    private readonly CoopPresenceAccess _access;
    private readonly CoopRoomSettingsApi _api;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly IDisposable _tick;
    private Task _work = Task.CompletedTask;
    private (object Session, DateTime Day)? _reported;
    private bool _stopping;

    internal CoopRoomRouteBReporter(CoopPresenceAccess access, CoopRoomSettingsApi api)
    {
        _access = access;
        _api = api;
        _tick = TickHub.RegisterBackground("联机狗粮房间 B 线状态", 25, Check);
    }

    private void Check()
    {
        lock (_gate)
        {
            if (_stopping || !_work.IsCompleted || RemoteLink.CoopOwnerSession is not { } session ||
                App.IsCoopClient && !App.CoopClientAuthorized) return;
            var now = DateTimeOffset.UtcNow.ToOffset(Beijing).DateTime;
            var day = DogfoodRecordReader.CurrentBusinessDay(now);
            if (_reported == (session, day) || !RunsRouteB(now, day)) return;
            _work = ReportAsync(session, day, _lifetime.Token);
        }
    }

    private bool RunsRouteB(DateTime now, DateTime day)
    {
        if (!AccountStateCenter.IsSnapshotCurrent) return false;
        string date = day.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);
        var mains = _access.ConfiguredSeats().Where(seat => seat.Selection.Role == LocalRole.Main).ToArray();
        return mains.Length != 0 && mains.All(main =>
        {
            var selection = main.Selection;
            if (_access.ReadRoleStatus(selection) is not { Settings.LocalAccountId.Length: > 0, RideIsCurrent: false } status ||
                status.Online.Online != CoopWriteOutcome.Rejected) return false;
            string account = status.Settings.LocalAccountId;
            if (AccountStateCenter.Get(account) is not { DogfoodValid: true, DogfoodRoute: DogfoodEndingRoute.EndingB } state ||
                state.DogfoodDate != date) return false;
            return !CoopMainOnlineKey.TryFrom(selection, out var key) || CoopMainOnlineRuntime.FindFlow(key) is not { } flow ||
                flow.AccountId != account || !flow.Enabled || flow.Paused || CoopMainOnlineRuntime.Route(flow, now) == DogfoodEndingRoute.EndingB;
        });
    }

    private async Task ReportAsync(object session, DateTime day, CancellationToken ct)
    {
        try
        {
            if (await _api.ReadAsync(session, ct).ConfigureAwait(false) is not { Room.Mode: "priority" }) return;
            var now = DateTimeOffset.UtcNow.ToOffset(Beijing).DateTime;
            if (ct.IsCancellationRequested || !ReferenceEquals(RemoteLink.CoopOwnerSession, session) ||
                DogfoodRecordReader.CurrentBusinessDay(now) != day || !RunsRouteB(now, day)) return;
            await _api.ReportRouteBAsync(session, ct).ConfigureAwait(false);
            lock (_gate) _reported = (session, day);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidOperationException)
        {
            ApplicationLog.Write("app", $"feature=coop_room phase=route_b result=unconfirmed error={e.GetType().Name}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task work;
        lock (_gate) { _stopping = true; work = _work; }
        _tick.Dispose();
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try { await work.ConfigureAwait(false); }
        finally { _lifetime.Dispose(); }
    }
}
