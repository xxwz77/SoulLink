using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Core;

namespace SoulLink.Services;

internal static partial class RemoteLink
{
    private sealed record Profile(string Endpoint, string DeviceId, string Username, bool Vip, bool CanControl,
        string ProtectedToken, string? Tier = null, bool? CanLive = null, int? MinBitrateKbps = null,
        int? MaxBitrateKbps = null, int? RelayBitrateKbps = null, string? TierLabel = null, string? BindingName = null,
        string? ComputerAlias = null);
    internal sealed record AccountReply(bool Ok, string? Token, string? Username, bool Vip, bool CanControl,
        string? Status, string? Error, string? ReviewToken = null, string? Tier = null, bool? CanLive = null,
        int? MinBitrateKbps = null, int? MaxBitrateKbps = null, int? RelayBitrateKbps = null, string? TierLabel = null,
        string? BindingName = null, bool? CanUploadRoutes = null)
    {
        public string? MembershipDisplayText { get; init; }
    }
    internal enum ReviewStatus { Pending, Approved, Disabled, Rejected, Expired }
    internal sealed record Device(string Id, string Name, bool Online, string? LanAddress = null, bool CanDelete = false)
    {
        public string ListLabel => Name + (Online ? "" : " · 离线");
    }
    internal sealed record Session(string Label, string User, int SessionId, bool Online, bool BgiRunning,
        string? TaskName, string? ConfigGroup, string? Screen);
    private sealed record PingReply(bool Ok, string? Service);
    private sealed record BindReply(bool Ok, string? DeviceToken, string? Error);
    private sealed record DevicesReply(bool Ok, List<Device>? Devices, string? Error);
    private sealed record OverviewReply(bool Ok, List<Session>? Sessions, string? Error, string? DeviceId = null);
    private sealed record ReviewReply(bool Ok, string? Status);
    private sealed record PermissionsReply(bool Ok, bool? Vip, bool? CanControl, string? Error, string? Username,
        string? Tier, bool? CanLive, int? MinBitrateKbps, int? MaxBitrateKbps, int? RelayBitrateKbps, string? TierLabel = null,
        string? BindingName = null, bool? CanUploadBgiJs = null, string? BgiJsRevision = null,
        string? RouteRepositoryRevision = null, bool? CanUploadRoutes = null, string? DesktopPluginRevision = null)
    {
        public string? MembershipDisplayText { get; init; }
    }

    private sealed class ActiveAccount(Profile profile, Uri endpoint, string token)
    {
        internal readonly Profile Profile = profile;
        internal readonly Uri Endpoint = endpoint;
        internal readonly string Token = token;
        internal readonly string BindingName = profile.BindingName ?? profile.Username;
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly object SessionIdentity = new();
        internal readonly CoopSessionTime RoomTime = new(TimeProvider.System);
        internal readonly RemoteDeviceTunnel.CloudRelayRate CloudRate = new(profile.RelayBitrateKbps);
        internal Task? PermissionRequest;
        internal Task? PermissionFeed;
        internal bool HasEventSnapshot;
        // Display-only metadata belongs to this login, never to the saved permission profile.
        internal string? MembershipDisplayText;
        internal bool? CanUploadRoutes;
        internal Task? RelayTask;
        internal Action? AbortControl;
        internal long NextPresenceCheck;
        internal DeviceNameBinding? NameBinding;
        internal Task? NameSync;
        internal ComputerAliasStatus NameStatus;
        internal long NextNameRetry;
    }

    internal const string PlatformHeader = "X-SoulLink-Platform";
    internal const string VersionHeader = "X-SoulLink-Version";
    internal const string ClientPlatform = "windows";
    private const int PresenceCheckIntervalMs = 120_000;
    internal static readonly string ClientVersion = typeof(RemoteLink).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HttpClient Client = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };
    private static readonly object Sync = new();
    private static string ProfilePath => Path.Combine(AppIdentity.DataDir, "remote-access.json");
    private static Profile _profile = new("", "", "", false, false, "");
    private static bool _loaded;
    private static bool _deviceOnline;
    private static string _deviceMessage = "";
    private static string _upgradeMessage = "";
    private static ActiveAccount? _activeAccount;

    internal static event Action? Changed;

    internal static (string Endpoint, string Username, bool SignedIn, bool Vip, string TierLabel, bool DeviceOnline,
        string DeviceMessage, string UpgradeMessage) State
    {
        get
        {
            lock (Sync)
            {
                EnsureLoaded();
                return (_profile.Endpoint, _profile.Username, _profile.ProtectedToken.Length > 0,
                    _profile.Vip, DisplayTier(_profile), _deviceOnline, _deviceMessage, _upgradeMessage);
            }
        }
    }

    internal static (string Endpoint, string Username, bool SignedIn, bool Vip, string TierLabel, bool DeviceOnline,
        string DeviceMessage, string UpgradeMessage) GetAccountDisplayState(out (string Text, string Description) badge)
    {
        lock (Sync)
        {
            var state = State;
            string? custom = _activeAccount?.MembershipDisplayText;
            badge = string.IsNullOrWhiteSpace(custom)
                ? (state.TierLabel, state.Vip ? "已开通 " + state.TierLabel : "未开通 VIP")
                : (custom, custom);
            return state;
        }
    }

    internal static event Action? UpdateEndpointChanged;

    internal static string? CurrentBoundDeviceId
    {
        get { lock (Sync) return _activeAccount is { } account ? BoundDeviceId(account) : null; }
    }

    internal static Uri? UpdateEndpoint
    {
        get
        {
            lock (Sync)
            {
                EnsureLoaded();
                return _profile.Endpoint.Length == 0 ? null : ParseEndpoint(_profile.Endpoint);
            }
        }
    }

    internal static Uri ParseEndpoint(string input)
    {
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps &&
             !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback &&
               Environment.GetEnvironmentVariable("SOULLINK_REMOTE_DEV_LOOPBACK") == "1")) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            uri.UserInfo.Length > 0 || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new ArgumentException("请输入 HTTPS 地址，可包含端口。", nameof(input));
        return uri;
    }

    internal static async Task TestAsync(Uri endpoint, CancellationToken cancellationToken = default)
    {
        var reply = await RequestAsync<PingReply>(endpoint, "ping", HttpMethod.Get, null, null, cancellationToken)
            .ConfigureAwait(false);
        if (!reply.Ok || reply.Service != "soullink-remote")
            throw new InvalidOperationException("此地址没有提供 SoulLink 远程服务。");
    }

    internal static void RememberEndpoint(Uri endpoint)
    {
        lock (Sync)
        {
            EnsureLoaded();
            if (_profile.ProtectedToken.Length > 0 && _profile.Endpoint != endpoint.AbsoluteUri)
                throw new InvalidOperationException("修改地址前请先退出当前账号。");
            if (_profile.Endpoint == endpoint.AbsoluteUri) return;
            Commit(_profile with { Endpoint = endpoint.AbsoluteUri });
        }
        UpdateEndpointChanged?.Invoke();
    }

    internal static async Task<ReviewStatus> ReviewAsync(Uri endpoint, string receipt, CancellationToken cancellationToken)
    {
        using var request = CreateCloudRequest(endpoint, "review", HttpMethod.Get, receipt);
        using var response = await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized) return ReviewStatus.Expired;
        if (response.StatusCode == HttpStatusCode.UpgradeRequired)
            throw new InvalidOperationException(await ReadUpgradeMessageAsync(response, cancellationToken).ConfigureAwait(false));
        response.EnsureSuccessStatusCode();
        var reply = await response.Content.ReadFromJsonAsync<ReviewReply>(Json, cancellationToken).ConfigureAwait(false);
        return reply is { Ok: true } ? reply.Status switch
        {
            "pending" => ReviewStatus.Pending,
            "approved" => ReviewStatus.Approved,
            "disabled" => ReviewStatus.Disabled,
            "rejected" => ReviewStatus.Rejected,
            _ => throw new InvalidOperationException("远程服务返回了无效的审核状态。")
        } : throw new InvalidOperationException("无法读取审核状态。");
    }

    internal static async Task<AccountReply> LoginAsync(Uri endpoint, string username, string password,
        CancellationToken cancellationToken = default)
    {
        var reply = await RequestAsync<AccountReply>(endpoint, "login", HttpMethod.Post, null,
            new { username, password }, cancellationToken).ConfigureAwait(false);
        if (!reply.Ok) return reply;
        if (string.IsNullOrWhiteSpace(reply.Token))
            throw new InvalidOperationException("远程服务没有返回有效的登录凭据。");
        string encrypted = SecretBox.Protect(reply.Token);
        if (!encrypted.StartsWith("dpapi:", StringComparison.Ordinal))
            throw new InvalidOperationException("无法保护远程登录凭据。");

        bool endpointChanged;
        lock (Sync)
        {
            EnsureLoaded();
            endpointChanged = _profile.Endpoint != endpoint.AbsoluteUri;
            var profile = _profile with
            {
                Endpoint = endpoint.AbsoluteUri,
                DeviceId = string.IsNullOrWhiteSpace(_profile.DeviceId) ? Guid.NewGuid().ToString("N") : _profile.DeviceId,
                Username = string.IsNullOrWhiteSpace(reply.Username) ? username : reply.Username,
                BindingName = string.IsNullOrEmpty(reply.BindingName) ? null : reply.BindingName,
                ProtectedToken = encrypted,
                Tier = null,
                TierLabel = null
            };
            profile = WithMembership(profile, new(true, reply.Vip, reply.CanControl, null, reply.Username, reply.Tier,
                reply.CanLive, reply.MinBitrateKbps, reply.MaxBitrateKbps, reply.RelayBitrateKbps, reply.TierLabel));
            Commit(profile);
            StartLocked(profile, reply.Token);
            if (_activeAccount != null)
            {
                _activeAccount.CanUploadRoutes = reply.CanUploadRoutes;
                _activeAccount.MembershipDisplayText = reply.MembershipDisplayText;
            }
        }
        if (endpointChanged) UpdateEndpointChanged?.Invoke();
        Changed?.Invoke();
        return reply;
    }

    internal static void StartSaved()
    {
        lock (Sync)
        {
            EnsureLoaded();
            if (_activeAccount != null || string.IsNullOrWhiteSpace(_profile.ProtectedToken)) return;
            var token = SecretBox.Unprotect(_profile.ProtectedToken);
            if (string.IsNullOrWhiteSpace(token)) return;
            StartLocked(_profile, token);
        }
        Changed?.Invoke();
    }

    internal static async Task LogOutAsync()
    {
        Profile previous;
        lock (Sync)
        {
            EnsureLoaded();
            previous = _profile;
            ClearAccountLocked();
        }
        Changed?.Invoke();
        var token = SecretBox.Unprotect(previous.ProtectedToken);
        if (string.IsNullOrWhiteSpace(token)) return;
        var reply = await RequestAsync<AccountReply>(ParseEndpoint(previous.Endpoint), "logout", HttpMethod.Post,
            token, new { }, CancellationToken.None).ConfigureAwait(false);
        if (!reply.Ok) throw new InvalidOperationException(reply.Error ?? "远程服务未确认注销。");
    }

    internal static void Stop()
    {
        lock (Sync) StopLocked();
    }

    internal static Task RefreshAccountAsync(CancellationToken cancellationToken = default)
    {
        Task refresh;
        lock (Sync)
        {
            if (_activeAccount == null) throw new InvalidOperationException("请先登录 SoulLink 远程账号。");
            if (_activeAccount.HasEventSnapshot) return Task.CompletedTask;
            refresh = GetPermissionRequestLocked(_activeAccount);
        }
        return refresh.WaitAsync(cancellationToken);
    }

    private static async Task RefreshPermissionsAsync(ActiveAccount account)
    {
        var (reply, status) = await RequestWithStatusAsync<PermissionsReply>(account.Endpoint, "me", HttpMethod.Get,
            account.Token, null, account.Lifetime.Token)
            .ConfigureAwait(false);
        if (status == HttpStatusCode.Unauthorized && !reply.Ok)
            ExpireAccount(account);
        if (status != HttpStatusCode.OK || !reply.Ok)
            throw new InvalidOperationException(reply.Error ?? "无法刷新远程账号权限。");
        UpdateMembership(account, reply);
    }

    private static void UpdateMembership(ActiveAccount account, PermissionsReply reply, bool fromEvents = false)
    {
        if (reply.Vip == null || reply.CanControl == null)
            throw new InvalidOperationException("远程服务返回了无效的账号权限。");
        lock (Sync)
        {
            if (_activeAccount != account || (!fromEvents && account.HasEventSnapshot)) return;
            bool hasBindingName = reply.BindingName is { Length: > 0 };
            if (hasBindingName ? !string.Equals(reply.BindingName, account.BindingName, StringComparison.Ordinal)
                : reply.Username is { Length: > 0 } username &&
                    !string.Equals(username, _profile.Username, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("远程服务返回了无效的账号权限。");
            if (fromEvents) account.HasEventSnapshot = true;
            bool uploadChanged = account.CanUploadRoutes != reply.CanUploadRoutes && reply.CanUploadRoutes.HasValue;
            if (uploadChanged) account.CanUploadRoutes = reply.CanUploadRoutes;
            var next = WithMembership(_profile, reply);
            if (hasBindingName && reply.Username is { Length: > 0 } currentName)
                next = next with { Username = currentName, BindingName = account.BindingName };
            if (next != _profile)
            {
                Commit(next);
                account.CloudRate.Set(next.RelayBitrateKbps);
            }
            else if (!uploadChanged && account.MembershipDisplayText == reply.MembershipDisplayText) return;
            account.MembershipDisplayText = reply.MembershipDisplayText;
        }
        Changed?.Invoke();
    }

    private static void ExpireAccount(ActiveAccount account)
    {
        lock (Sync)
        {
            if (_activeAccount != account) return;
            ClearAccountLocked();
        }
        Changed?.Invoke();
    }

    private static void ClearAccountLocked()
    {
        Commit(new Profile(_profile.Endpoint, _profile.DeviceId, "", false, false, "", ComputerAlias: _profile.ComputerAlias));
        StopLocked();
        _deviceMessage = "";
        _upgradeMessage = "";
    }

    private static Task GetPermissionRequestLocked(ActiveAccount account)
    {
        if (account.PermissionRequest is { IsCompleted: false } pending) return pending;
        var request = account.PermissionRequest = Task.Run(() => RefreshPermissionsAsync(account));
        _ = ObservePermissionRequestAsync(request);
        return request;
    }

    private static async Task ObservePermissionRequestAsync(Task request)
    {
        try { await request.ConfigureAwait(false); }
        catch (Exception) { /* Keep the last confirmed permissions until the server next responds. */ }
    }

    internal static async Task<IReadOnlyList<Device>> DevicesAsync(CancellationToken cancellationToken)
    {
        var (_, endpoint, token) = SignedIn();
        var reply = await RequestAsync<DevicesReply>(endpoint, "devices", HttpMethod.Get, token, null, cancellationToken)
            .ConfigureAwait(false);
        if (!reply.Ok) throw new InvalidOperationException(reply.Error ?? "无法读取设备列表。");
        return reply.Devices ?? [];
    }

    private sealed record CoopTicketReply(bool Ok, string? Ticket, DateTimeOffset? ExpiresAt);

    // Keep room signatures and lease checks on one clock. Never change the PC clock
    // or use a sample from an earlier login after switching accounts.
    internal static TimeProvider CoopClock { get; } = new CurrentRoomClock();
    private sealed class CurrentRoomClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            lock (Sync) return _activeAccount?.RoomTime.UtcNow ?? DateTimeOffset.UtcNow;
        }
    }

    internal sealed class CoopTicket(string value, long sent, DateTimeOffset? issued, DateTimeOffset? expires)
    {
        internal string Value { get; } = value;
        private static readonly TimeSpan Margin = TimeSpan.FromSeconds(12);
        // Count transport and preparation time even when the reply is already stale
        // and cannot seed the clock. Keep the existing 90 s upper bound for old replies.
        private readonly TimeSpan _lifetime = issued is { } start && expires is { } end &&
            end - start < TimeSpan.FromSeconds(90) ? end - start : TimeSpan.FromSeconds(90);
        internal bool NeedsRefresh => TimeProvider.System.GetElapsedTime(sent) + Margin >= _lifetime;
        internal bool NearExpiry(DateTimeOffset serverNow) =>
            NeedsRefresh || expires is { } until && until - serverNow <= Margin;
    }

    // Retain the old entry point for modules that only use the ticket string.
    internal static async Task<string> CoopTicketAsync(string action, Guid seat, Guid commandId,
        Guid? targetSeat, Guid? targetLease, CancellationToken ct) =>
        (await RequestCoopTicketAsync(action, seat, commandId, targetSeat, targetLease,
            CoopOwnerSession, Client, ct).ConfigureAwait(false)).Value;

    internal static async Task<CoopTicket> RequestCoopTicketAsync(string action, Guid seat, Guid commandId,
        Guid? targetSeat, Guid? targetLease, object? session, HttpClient transport, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ActiveAccount account;
        lock (Sync)
        {
            account = _activeAccount ?? throw new HttpRequestException(
                "请登录 SoulLink 远程账号。", null, HttpStatusCode.Unauthorized);
            if (!ReferenceEquals(account.SessionIdentity, session)) throw new OperationCanceledException(ct);
        }
        DateTimeOffset? responseDate = null;
        long sent = TimeProvider.System.GetTimestamp();
        var (reply, status) = await RequestWithStatusAsync<CoopTicketReply>(account.Endpoint, "coop/ticket",
            HttpMethod.Post, account.Token, new { action, seat, commandId, targetSeat, targetLease }, ct,
            date => responseDate = date, transport).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        lock (Sync)
        {
            if (_activeAccount != account) throw new OperationCanceledException(ct);
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                ApplicationLog.Write("app", $"feature=coop_presence phase=ticket http={(int)status}");
                throw new HttpRequestException(status == HttpStatusCode.Forbidden
                    ? "当前账号未获联机狗粮授权。" : "请登录 SoulLink 远程账号。", null, status);
            }
            if (status != HttpStatusCode.OK || !reply.Ok || string.IsNullOrEmpty(reply.Ticket))
                throw new HttpRequestException("无法确认当前 SoulLink 账号。");
            DateTimeOffset? date = null;
            if (account.Endpoint.Scheme == Uri.UriSchemeHttps)
            {
                date = responseDate ?? CoopSessionTime.IssueTime(reply.Ticket, reply.ExpiresAt);
                if (date is { } server)
                {
                    var previous = account.RoomTime.UtcNow;
                    bool synchronized = reply.ExpiresAt.HasValue
                        ? account.RoomTime.Observe(sent, server, reply.ExpiresAt)
                        : account.RoomTime.ObserveServer(sent, server);
                    if (synchronized && (server - previous).Duration() > TimeSpan.FromSeconds(5))
                        ApplicationLog.Write("app", "feature=coop_presence phase=clock result=adjusted");
                }
            }
            return new CoopTicket(reply.Ticket, sent, date, reply.ExpiresAt);
        }
    }

    internal static async Task DeleteDeviceAsync(Device device, CancellationToken cancellationToken)
    {
        if (!IsIdentifier(device.Id) || device.Online || !device.CanDelete)
            throw new InvalidOperationException("设备当前不可删除。");
        var (_, endpoint, token) = SignedIn();
        var (reply, status) = await RequestWithStatusAsync<BindReply>(endpoint, $"devices/{device.Id}",
            HttpMethod.Delete, token, null, cancellationToken).ConfigureAwait(false);
        if (status == HttpStatusCode.Conflict) throw new InvalidOperationException("设备状态已改变，请刷新列表。");
        if (!reply.Ok) throw new InvalidOperationException("删除失败，请刷新后重试。");
    }

    internal static async Task<IReadOnlyList<Session>> OverviewAsync(Device device, CancellationToken cancellationToken)
    {
        if (!IsIdentifier(device.Id)) throw new ArgumentException("设备编号无效。", nameof(device));
        var (profile, endpoint, token) = SignedIn();
        if (string.Equals(device.Id, CurrentBoundDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            var local = await WebServer.RemoteOverviewAsync(false, profile.CanLive ?? profile.Vip, profile.CanControl)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return local.Deserialize<OverviewReply>(Json)?.Sessions ?? [];
        }
        if (await TryLanOverviewAsync(device, cancellationToken).ConfigureAwait(false) is { } direct)
            return direct;
        var reply = await RequestAsync<OverviewReply>(endpoint, $"devices/{device.Id}/proxy/api/sessions",
            HttpMethod.Get, token, null, cancellationToken).ConfigureAwait(false);
        if (!reply.Ok) throw new InvalidOperationException(reply.Error ?? "无法读取设备概览。");
        return reply.Sessions ?? [];
    }

    private static (Profile Profile, Uri Endpoint, string Token) SignedIn()
    {
        Profile profile;
        lock (Sync)
        {
            EnsureLoaded();
            profile = _profile;
        }
        var token = SecretBox.Unprotect(profile.ProtectedToken);
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("请先登录 SoulLink 远程账号。");
        return (profile, ParseEndpoint(profile.Endpoint), token);
    }

    private static void StartLocked(Profile profile, string token)
    {
        StopLocked();
        var account = new ActiveAccount(profile, ParseEndpoint(profile.Endpoint), token);
        _activeAccount = account;
        _deviceMessage = "正在绑定本机…";
        _upgradeMessage = "";
        account.PermissionFeed = Task.Run(() => MaintainAccountEventsAsync(account));
        if (!App.IsCoopClient)
            account.RelayTask = Task.Run(() => MaintainDeviceAsync(account));
    }

    private static void StopLocked()
    {
        var account = _activeAccount;
        _activeAccount = null;
        if (account != null)
        {
            account.Lifetime.Cancel();
            _ = DisposeAccountAsync(account);
        }
        _deviceOnline = false;
    }

    private static async Task DisposeAccountAsync(ActiveAccount account)
    {
        try
        {
            await Task.WhenAll(account.RelayTask ?? Task.CompletedTask, account.PermissionRequest ?? Task.CompletedTask,
                account.PermissionFeed ?? Task.CompletedTask, account.NameSync ?? Task.CompletedTask)
                .ConfigureAwait(false);
        }
        catch (Exception) { }
        finally { account.Lifetime.Dispose(); }
    }

    private static string BoundDeviceId(ActiveAccount account)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{account.Profile.DeviceId}\n{account.Endpoint.AbsoluteUri}\n{account.BindingName}"));
        return new Guid(hash.AsSpan(0, 16)).ToString("N");
    }

    private static async Task MaintainDeviceAsync(ActiveAccount account)
    {
        CancellationToken ct = account.Lifetime.Token;
        if (ct.IsCancellationRequested) return;
        using var localFeatures = WebHost.UseOfficialRelay();
        string? deviceToken = null;
        int failures = 0;
        var endpoint = account.Endpoint;
        string deviceId = BoundDeviceId(account);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(deviceToken))
                {
                    string name;
                    lock (Sync) name = EffectiveComputerName(_profile);
                    var (binding, status) = await RequestWithStatusAsync<BindReply>(endpoint, "devices/bind", HttpMethod.Post, account.Token,
                        new { id = deviceId, name }, ct).ConfigureAwait(false);
                    if (status == HttpStatusCode.Unauthorized)
                    {
                        ExpireAccount(account);
                        return;
                    }
                    if (!binding.Ok || string.IsNullOrWhiteSpace(binding.DeviceToken))
                    {
                        ReportDevice(account, false, binding.Error ?? "本机绑定失败，稍后重试。");
                        await Task.Delay(TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
                        continue;
                    }
                    deviceToken = binding.DeviceToken;
                    RecordDeviceNameBinding(account, new(deviceToken, name));
                }

                await RemoteDeviceTunnel.RunAsync(endpoint, deviceId, deviceToken,
                    () => Permissions(account), account.CloudRate, localFeatures,
                    abort =>
                    {
                        lock (Sync)
                        {
                            if (_activeAccount != account) return;
                            QueueComputerNameSyncLocked(account);
                            account.AbortControl = abort;
                            account.NextPresenceCheck = Environment.TickCount64 + PresenceCheckIntervalMs;
                        }
                        failures = 0;
                        ReportDevice(account, true, "本机已连接");
                    }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized)
            {
                App.AppendDiagLog("RemoteLink: device authorization rejected; renewing binding.");
                deviceToken = null;
                RecordDeviceNameBinding(account, null);
            }
            catch (Exception error)
            {
                if (failures == 0)
                    App.AppendDiagLog($"RemoteLink: connection interrupted ({error.GetType().Name}); retrying.");
            }
            finally { lock (Sync) account.AbortControl = null; }
            ReportDevice(account, false, "远程连接中断，正在重连…");
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(25, 1 << Math.Min(failures++, 5))), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }

    // A proxy can keep the client socket open after the relay has lost the registered device.
    // Reuse the account heartbeat and check the same presence that the mobile clients see.
    private static async Task CheckDevicePresenceAsync(ActiveAccount account, CancellationToken ct)
    {
        Action abort;
        lock (Sync)
        {
            long now = Environment.TickCount64;
            if (_activeAccount != account) return;
            if (account.NameStatus == ComputerAliasStatus.Retry && now >= account.NextNameRetry)
                QueueComputerNameSyncLocked(account);
            if (account.AbortControl is not { } current || now < account.NextPresenceCheck) return;
            account.NextPresenceCheck = now + PresenceCheckIntervalMs;
            abort = current;
        }
        var deviceId = BoundDeviceId(account);
        try
        {
            var (reply, status) = await RequestWithStatusAsync<DevicesReply>(account.Endpoint, "devices", HttpMethod.Get,
                account.Token, null, ct).ConfigureAwait(false);
            if (status != HttpStatusCode.OK || !reply.Ok ||
                reply.Devices?.Find(device => device.Id == deviceId) is not { Online: false }) return;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException ||
            ex is OperationCanceledException && !ct.IsCancellationRequested) { return; }
        lock (Sync)
        {
            if (_activeAccount != account || account.AbortControl != abort) return;
        }
        App.AppendDiagLog("RemoteLink: relay reported this connected device offline; reopening control connection.");
        abort();
    }

    private static (bool CanLive, bool CanControl) Permissions(ActiveAccount account)
    {
        lock (Sync) return _activeAccount == account ? (_profile.CanLive ?? _profile.Vip, _profile.CanControl) : (false, false);
    }

    private static void ReportDevice(ActiveAccount account, bool online, string text)
    {
        lock (Sync)
        {
            if (_activeAccount != account || (_deviceOnline == online && _deviceMessage == text)) return;
            _deviceOnline = online;
            _deviceMessage = text;
        }
        Changed?.Invoke();
    }

    private static async Task<T> RequestAsync<T>(Uri endpoint, string path, HttpMethod method, string? token,
        object? body, CancellationToken ct)
        => (await RequestWithStatusAsync<T>(endpoint, path, method, token, body, ct).ConfigureAwait(false)).Reply;

    private static async Task<(T Reply, HttpStatusCode Status)> RequestWithStatusAsync<T>(Uri endpoint, string path,
        HttpMethod method, string? token, object? body, CancellationToken ct, Action<DateTimeOffset?>? observeDate = null,
        HttpClient? transport = null)
    {
        using var request = CreateCloudRequest(endpoint, path, method, token);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);
        using var response = await (transport ?? Client).SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.UpgradeRequired)
        {
            string upgrade = await ReadUpgradeMessageAsync(response, ct).ConfigureAwait(false);
            ActiveAccount? account;
            lock (Sync)
                account = _activeAccount is { } current && current.Token == token && current.Endpoint == endpoint ? current : null;
            if (account != null) SetUpgradeMessage(account, upgrade);
            throw new InvalidOperationException(upgrade);
        }
        string raw = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            var reply = JsonSerializer.Deserialize<T>(raw, Json) ?? throw new JsonException("空响应。");
            observeDate?.Invoke(response.Headers.Date);
            return (reply, response.StatusCode);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"远程服务返回无效响应（HTTP {(int)response.StatusCode}）。");
        }
    }

    internal static bool IsIdentifier(string? value) => value is { Length: 32 } && Guid.TryParseExact(value, "N", out _);

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (!File.Exists(ProfilePath)) return;
            var profile = JsonSerializer.Deserialize<Profile>(File.ReadAllText(ProfilePath), Json);
            if (profile != null)
            {
                string endpoint = string.IsNullOrWhiteSpace(profile.Endpoint) ? "" : ParseEndpoint(profile.Endpoint).AbsoluteUri;
                _profile = profile with
                {
                    Endpoint = endpoint,
                    Username = profile.Username ?? "",
                    ComputerAlias = NormalizeComputerAlias(profile.ComputerAlias),
                    DeviceId = IsIdentifier(profile.DeviceId) ? profile.DeviceId : "",
                    ProtectedToken = endpoint.Length > 0 && profile.ProtectedToken?.StartsWith("dpapi:", StringComparison.Ordinal) == true &&
                        IsIdentifier(profile.DeviceId) ? profile.ProtectedToken : ""
                };
            }
        }
        catch (Exception) { }
    }

    private static void Commit(Profile profile)
    {
        Directory.CreateDirectory(AppIdentity.DataDir);
        string pending = ProfilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(profile, Json));
            File.Move(pending, ProfilePath, overwrite: true);
            _profile = profile;
        }
        finally { try { File.Delete(pending); } catch (IOException) { } }
    }
}
