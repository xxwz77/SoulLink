using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed record CoopOnlineMember(Guid Seat, string Label, string Role,
    [property: JsonPropertyName("ownerLabel")] string? AccountName = null, bool IsMine = false, Guid? LeaseId = null,
    string? RoomId = null, string? RoomName = null)
{
    internal string DisplayRoom => RoomName ?? (RoomId == null ? "公共房间" : "私人房间");
}
internal sealed record CoopPresenceRoster(Guid Room, CoopOnlineMember[] Members);
internal sealed record CoopRoleSettings(string Name, string Uid, bool Main, string LocalAccountId, string GroupName,
    bool Requeue, TimeOnly? Cutoff, string SoloGroupName = "", string StandbyGroupName = "");
internal sealed record CoopRoleStatus(CoopRoleSettings Settings, CoopStatus Online, CoopPresenceRide? Ride,
    LocalExecutionState? LaunchState, CoopHostSeatState? Entry, CoopGuestReleaseState? Release, bool RideIsCurrent);

internal sealed partial class CoopPresenceAccess : ICoopWaitRoomAccess, INativeCoopPorts, IModuleEntitlementSource, IDisposable
{
    internal static readonly Guid RoomId = new("ba1f8443-9e04-4a06-b1dc-63fb80da707e");
    private sealed record Profile(Guid Seat, string Name, string Uid, bool Main, byte[] Secret, string Origin,
        string LocalAccountId = "", string GroupName = "", bool Requeue = false, TimeOnly? Cutoff = null,
        string SoloGroupName = "",
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] byte[]? NameImage = null,
        string StandbyGroupName = "",
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] Guid RoleGeneration = default)
    {
        public byte[] Secret { get; set; } = Secret;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public byte[]? PendingSecret { get; set; }
        // The active receipt snapshot may change without rebinding role authorization.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public byte[]? ActiveNameImage { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public Guid ActiveNameImageCommand { get; set; }
    }
    private sealed record Receipt(Guid Room, Guid Seat, Guid CommandId, Guid LeaseId, DateTimeOffset ExpiresAt,
        long Revision, long? CurrentRevision, Guid? CompletedHostRide = null, string? TerminalReason = null,
        Guid? FrozenByRideId = null, DateTimeOffset? FrozenUntil = null);
    private sealed record PresenceError(string? Error);
    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly byte[] _responseKey;
    private readonly string _file;
    private readonly CoopRoleImageStore _roleImages;
    private readonly Lock _gate = new();
    private readonly INativeCoopJournal _journal;
    // A two-minute lease renews after about 30 seconds (two background ticks).
    private static readonly TimeSpan RenewBefore = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan MaxLease = TimeSpan.FromMinutes(31);
    private readonly CancellationTokenSource _heartbeatLife = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _presenceWrites = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _roleChanges = new();
    private readonly ConcurrentDictionary<Guid, Guid> _renewDenied = new();
    private readonly ConcurrentDictionary<Guid, Guid> _ownerLinked = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _ownerRetryAfter = new();
    private readonly IDisposable? _heartbeat;
    private Task _leaseHeartbeatPending = Task.CompletedTask;
    private Task _heartbeatPending = Task.CompletedTask;
    private bool _heartbeatStopped;
    private int _disposed;
    private Profile[] _profiles;
    public NativeCoopHost Host { get; }

    internal CoopPresenceAccess(string root, ICoopRideRules rideRules) : this(root, RemoteLink.CoopClock,
        new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }, startHeartbeat: true, rideRules: rideRules) { }

    internal CoopPresenceAccess(string root, TimeProvider clock, HttpMessageHandler handler, bool startHeartbeat,
        byte[]? responseKey = null, ICoopRideRules? rideRules = null)
    {
        _journal = CoopRoomJournal.OpenJournal(root);
        _file = Path.Combine(root, "coop-wait-room", "presence-profiles.json");
        _mainRoleManualStops = new(root);
        _hostFailureQueue = new(root, clock);
        _roleImages = new(Path.Combine(root, "coop-wait-room", "role-images"));
        _profiles = File.Exists(_file) ? JsonSerializer.Deserialize<Profile[]>(File.ReadAllBytes(_file))
            ?? throw new InvalidDataException("角色资料无效") : [];
        _clock = clock;
        _rideRules = rideRules;
        _responseKey = responseKey?.ToArray() ?? CoopPresenceResponse.PinnedKey();
        _http = new(handler) { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 600 * 1024 };
        Host = new(_journal, this, this, _clock);
        try { MigrateRoleImages(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ApplicationLog.Write("app", $"feature=coop_presence phase=migrate_role_screenshots error={error.GetType().Name}");
        }
        if (startHeartbeat)
        {
            AccountStateCenter.AccountChanged += OnHostRuntimeChanged;
            RunRecordStore.LiveCoopProhibitionRecorded += OnLiveCoopProhibitionRecorded;
            RunRecordStore.LiveCoopHostSeatChanged += OnLiveCoopHostSeatChanged;
            _heartbeat = TickHub.RegisterBackground("CoopPresence.Heartbeat", 15, QueueHeartbeat);
        }
    }

    internal static string Origin => LobbyApi.ConfiguredUrl.TrimEnd('/');
    private static bool ClientAccessAllowed => !App.IsCoopClient || App.CoopClientAuthorized && !StandaloneExiting;
    internal CoopWaitRoomSeat AddProfile(string name, string uid, bool main, string localAccountId = "",
        string groupName = "", bool requeue = false, TimeOnly? cutoff = null) =>
        AddProfile(name, uid, main, localAccountId, groupName, requeue, cutoff, soloGroupName: null);

    internal CoopWaitRoomSeat AddProfile(string name, string uid, bool main, string localAccountId, string groupName,
        bool requeue, TimeOnly? cutoff, string? soloGroupName, byte[]? nameImage = null)
        => AddProfile(name, uid, main, localAccountId, groupName, requeue, cutoff, soloGroupName, nameImage, null);

    internal CoopWaitRoomSeat AddProfile(string name, string uid, bool main, string localAccountId, string groupName,
        bool requeue, TimeOnly? cutoff, string? soloGroupName, byte[]? nameImage, string? standbyGroupName)
    {
        string origin = Origin;
        if (origin.Length == 0) throw new InvalidOperationException("请先保存互联服务器地址。");
        (name, uid) = NormalizeRoleIdentity(name, uid);
        var image = RequireRoleImage(nameImage);
        if (localAccountId.Length != 0 || groupName.Length != 0 || soloGroupName != null)
            ValidateRoleMapping(localAccountId, groupName, main, main ? soloGroupName : null, main ? standbyGroupName : null);
        lock (_gate)
        {
            if (_profiles.Any(p => p.Origin == origin && p.Uid == uid)) throw new InvalidOperationException("这个 UID 已添加。");
            EnsureSessionAvailable(origin, localAccountId, Guid.Empty);
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var secret = key.ExportPkcs8PrivateKey();
            Profile profile;
            try
            {
                profile = new(new Guid(SHA256.HashData(key.ExportSubjectPublicKeyInfo()).AsSpan(0,16)), name, uid, main,
                    ProtectedData.Protect(secret, null, DataProtectionScope.CurrentUser), origin, localAccountId, groupName,
                    !main && requeue, main ? null : cutoff, main ? soloGroupName ?? "" : "",
                    StandbyGroupName: main ? standbyGroupName ?? "" : "");
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
            _roleImages.Save(RequireImagePath(profile), image, overwrite: false, () => SaveProfiles([.. _profiles, profile]));
            return Seat(profile);
        }
    }

    internal static (string Name, string Uid) NormalizeRoleIdentity(string name, string uid)
    {
        name = name.Trim();
        uid = uid.Trim();
        if (name.Length is 0 or > 40 || name.Any(char.IsControl) || uid.Length is < 9 or > 10 || !uid.All(char.IsAsciiDigit))
            throw new ArgumentException("请填写角色昵称和 9 至 10 位游戏 UID。");
        return (name, uid);
    }

    internal CoopRoleSettings? ReadRoleSettings(CoopSelection selection) => Find(selection) is { } profile
        ? new(profile.Name, profile.Uid, profile.Main, profile.LocalAccountId, profile.GroupName,
            !profile.Main && profile.Requeue, profile.Main ? null : profile.Cutoff,
            profile.Main ? profile.SoloGroupName ?? "" : "", profile.Main ? profile.StandbyGroupName ?? "" : "")
        : null;

    internal string EnsureRoleImageDirectory()
    {
        lock (_gate)
        {
            string path = _roleImages.EnsureDirectory();
            MigrateRoleImages();
            return path;
        }
    }

    internal string? RoleImagePath(CoopSelection selection) => Find(selection) is { } profile ? ImagePath(profile) : null;
    internal byte[]? ReadRoleImage(CoopSelection selection) => _roleImages.Read(RoleImagePath(selection));
    internal bool HasRoleImage(CoopSelection selection) => _roleImages.HasImage(RoleImagePath(selection));

    internal bool RoleImageDiffersFromActiveLease(CoopSelection selection, byte[]? managedImage) =>
        Find(selection) is { ActiveNameImage: { } snapshot } profile && ReadLease(selection) is { } lease &&
        lease.CommandId == profile.ActiveNameImageCommand && !snapshot.AsSpan().SequenceEqual(managedImage);

    internal CoopRoleStatus? ReadRoleStatus(CoopSelection selection)
    {
        if (ReadRoleSettings(selection) is not { } settings) return null;
        selection = CurrentLeaseRole(selection);
        var state = _journal.Read(selection.Account);
        var slot = state.Rooms.GetValueOrDefault(selection.Room);
        if (slot?.Selection.Seat != selection.Seat || slot.Selection.BindingGeneration != selection.BindingGeneration) slot = null;
        var ride = slot?.PresenceRide;
        var launch = ride != null && state.DispatchedAttempts.TryGetValue(ride.Ride, out var result)
            ? (LocalExecutionState?)result : null;
        return new(settings, Host.Read(selection), ride, launch, slot?.HostSeats, slot?.GuestRelease,
            ride != null && slot is { Canceled: false, Online: { } online } && slot.Selection == selection &&
            online.Lease == ride.Lease && online.Until > _clock.GetUtcNow());
    }

    internal Task UpdateRoleSettingsAsync(CoopSelection selection, string accountId, string groupName,
        bool requeue, TimeOnly? cutoff, CancellationToken ct) =>
        UpdateRoleSettingsAsync(selection, accountId, groupName, requeue, cutoff, soloGroupName: null, ct);

    internal Task UpdateRoleSettingsAsync(CoopSelection selection, string accountId, string groupName,
        bool requeue, TimeOnly? cutoff, string? soloGroupName, CancellationToken ct, byte[]? nameImage = null)
        => UpdateRoleSettingsAsync(selection, accountId, groupName, requeue, cutoff, soloGroupName, ct, nameImage, null);

    internal Task UpdateRoleSettingsAsync(CoopSelection selection, string accountId, string groupName,
        bool requeue, TimeOnly? cutoff, string? soloGroupName, CancellationToken ct, byte[]? nameImage, string? standbyGroupName,
        bool? mainRole = null) => UpdateRoleSettingsAsync(selection, accountId, groupName, requeue, cutoff, soloGroupName,
            ct, nameImage, standbyGroupName, mainRole, identity: null);

    internal async Task UpdateRoleSettingsAsync(CoopSelection selection, string accountId, string groupName,
        bool requeue, TimeOnly? cutoff, string? soloGroupName, CancellationToken ct, byte[]? nameImage, string? standbyGroupName,
        bool? mainRole, (string Name, string Uid)? identity)
    {
        var original = Find(selection) ?? throw new InvalidOperationException("当前房间中找不到这个角色。");
        bool main = mainRole ?? original.Main;
        if (identity is { } requested) identity = NormalizeRoleIdentity(requested.Name, requested.Uid);
        ValidateRoleMapping(accountId, groupName, main, main ? soloGroupName : null, main ? standbyGroupName : null);
        byte[]? image = nameImage == null ? null : RequireRoleImage(nameImage);
        var roleGate = RoleGate(selection);
        await roleGate.WaitAsync(ct).ConfigureAwait(false);
        bool retireSchedule = false;
        try
        {
            var gate = WriteGate(selection);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                bool offline = IsRoleOffline(selection);
                lock (_gate)
                {
                    ct.ThrowIfCancellationRequested();
                    var profile = Find(selection) ?? throw new InvalidOperationException("当前房间中找不到这个角色。");
                    if (identity != null && (profile.Name != original.Name || profile.Uid != original.Uid))
                        throw new InvalidOperationException("角色资料已变化，请重新打开编辑。");
                    EnsureSessionAvailable(profile.Origin, accountId, profile.Seat);
                    string name = identity?.Name ?? profile.Name;
                    string uid = identity?.Uid ?? profile.Uid;
                    bool changeUid = profile.Uid != uid;
                    if (changeUid && _profiles.Any(other => other.Origin == profile.Origin && other.Seat != profile.Seat && other.Uid == uid))
                        throw new InvalidOperationException("这个 UID 已添加。");
                    bool changeIdentity = changeUid || profile.Name != name;
                    bool changeType = profile.Main != main;
                    bool changeBinding = changeType || changeUid;
                    // Older module builds omit the solo group. Preserve it only within its original account.
                    string existingSolo = profile.LocalAccountId == accountId &&
                        !string.Equals(profile.SoloGroupName, groupName, StringComparison.OrdinalIgnoreCase)
                        ? profile.SoloGroupName ?? "" : "";
                    var updated = profile with
                    {
                        Name = name, Uid = uid, Main = main, LocalAccountId = accountId, GroupName = groupName,
                        RoleGeneration = changeBinding ? Guid.NewGuid() : profile.RoleGeneration,
                        Requeue = !main && !changeBinding && requeue, Cutoff = main || changeBinding ? null : cutoff,
                        SoloGroupName = main ? soloGroupName ?? existingSolo : "",
                        StandbyGroupName = main ? standbyGroupName ?? (profile.LocalAccountId == accountId ? profile.StandbyGroupName : "") : "",
                        NameImage = image == null && !changeIdentity ? profile.NameImage : null,
                    };
                    if (image == null && updated == profile) return;
                    if (!offline) throw new InvalidOperationException(changeIdentity ? "请确认该角色已下线后，再修改昵称或 UID。"
                        : changeType ? "请确认该角色已下线后，再修改角色类型。"
                        : "请确认角色已下线后，再修改会话、配置组或昵称截图。");
                    if (changeBinding)
                    {
                        updated.ActiveNameImage = null;
                        updated.ActiveNameImageCommand = Guid.Empty;
                    }
                    void Commit() => ReplaceProfile(profile, updated);
                    if (changeIdentity)
                        SaveRoleIdentityImage(profile, updated, image, Commit);
                    else if (image == null) Commit();
                    else _roleImages.Save(RequireImagePath(profile), image, overwrite: true, updated == profile ? null : Commit);
                    retireSchedule = changeBinding;
                }
            }
            finally { gate.Release(); }
        }
        finally { roleGate.Release(); }
        if (retireSchedule) await CoopMainOnlineRuntime.RetireRoleScheduleAsync(Seat(original).Selection, original.LocalAccountId).ConfigureAwait(false);
    }

    private void SaveRoleIdentityImage(Profile prior, Profile updated, byte[]? replacement, Action commit)
    {
        string? previousPath = ImagePath(prior);
        string nextPath = RequireImagePath(updated);
        var previous = _roleImages.Read(previousPath);
        byte[] image = replacement ?? previous ?? RequireRoleImage(prior.NameImage);
        if (string.Equals(previousPath, nextPath, StringComparison.OrdinalIgnoreCase))
        {
            if (replacement == null && previous != null) commit();
            else _roleImages.Save(nextPath, image, overwrite: true, commit);
            return;
        }

        // Keep the old image until the new profile has been committed. An interrupted save may already have written the same image.
        if (image.AsSpan().SequenceEqual(_roleImages.Read(nextPath))) commit();
        else _roleImages.Save(nextPath, image, overwrite: false, commit);
        _roleImages.DeleteIfUnchanged(previousPath, previous);
    }

    internal bool IsRoleOffline(CoopSelection selection) => Find(selection) != null &&
        Host.Read(CurrentLeaseRole(selection)).Online is not (CoopWriteOutcome.Pending or CoopWriteOutcome.Unknown or CoopWriteOutcome.Confirmed);

    private void EnsureSessionAvailable(string origin, string accountId, Guid except)
    {
        if (accountId.Length != 0 && _profiles.Any(p => p.Origin == origin && p.LocalAccountId == accountId && p.Seat != except))
            throw new InvalidOperationException("该会话已绑定其他角色，请选择空闲会话或编辑已绑定角色。");
    }

    internal bool HasUniqueSessionBinding(CoopSelection selection)
    {
        lock (_gate)
            return Find(selection) is { LocalAccountId.Length: > 0 } p &&
                !_profiles.Any(other => other.Origin == p.Origin && other.LocalAccountId == p.LocalAccountId && other.Seat != p.Seat);
    }

    internal async Task KeepSessionRoleAsync(CoopSelection selected, string accountId, CancellationToken ct)
    {
        Profile[] others;
        Profile[] OtherBindings(Profile keep) => _profiles.Where(p => p.Origin == keep.Origin &&
            p.LocalAccountId == accountId && p.Seat != keep.Seat).OrderBy(p => p.Seat).ToArray();
        Profile Current() => Find(selected) is { } p && accountId.Length > 0 && p.LocalAccountId == accountId
            ? p : throw new InvalidOperationException("角色绑定已变化，请重新选择。");
        lock (_gate) others = OtherBindings(Current());
        if (others.Length == 0) return;
        var held = new List<SemaphoreSlim>(others.Length);
        try
        {
            foreach (var profile in others)
            {
                var gate = WriteGate(Seat(profile).Selection);
                await gate.WaitAsync(ct).ConfigureAwait(false);
                held.Add(gate);
            }
            // Read journal state outside the profile lock. Pending requests also prevent unbinding.
            if (others.Any(p => !IsRoleOffline(Seat(p).Selection)))
                throw new InvalidOperationException("请先下线需要解除绑定的角色。");
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                if (!OtherBindings(Current()).SequenceEqual(others)) throw new InvalidOperationException("角色绑定已变化，请重新选择。");
                var detached = others.Select(p => p.Seat).ToHashSet();
                SaveProfiles(_profiles.Select(p => detached.Contains(p.Seat) && p.Origin == Origin
                    ? p with { LocalAccountId = "", RoleGeneration = Guid.NewGuid(), ActiveNameImage = null,
                        ActiveNameImageCommand = Guid.Empty } : p).ToArray());
            }
        }
        finally { foreach (var gate in held) gate.Release(); }
        foreach (var profile in others)
            await CoopMainOnlineRuntime.RetireRoleScheduleAsync(Seat(profile).Selection, accountId).ConfigureAwait(false);
    }

    private static byte[] RequireRoleImage(byte[]? image)
    {
        return CoopRoleImage.NormalizePng(image) ?? throw new ArgumentException("请添加一张可读取的游戏昵称截图。");
    }

    private string? ImagePath(Profile profile) => _roleImages.PathFor(profile.Uid, profile.Name, profile.Seat);

    private string RequireImagePath(Profile profile) => ImagePath(profile) ??
        throw new InvalidDataException("角色 UID 或席位无效，无法定位昵称截图。");

    private void MigrateRoleImages()
    {
        if (!_profiles.Any(profile => profile.NameImage != null)) return;
        var migrated = _profiles.ToArray();
        bool changed = false;
        for (int index = 0; index < migrated.Length; index++)
        {
            var profile = migrated[index];
            if (profile.NameImage == null) continue;
            try
            {
                if (CoopRoleImage.NormalizePng(profile.NameImage) is not { } image) continue;
                _roleImages.Migrate(RequireImagePath(profile), image);
                var active = ReadSlot(Seat(profile).Selection)?.Online;
                bool keepSnapshot = profile.ActiveNameImage == null && active is
                    { Status: CoopWriteOutcome.Pending or CoopWriteOutcome.Unknown or CoopWriteOutcome.Confirmed };
                migrated[index] = profile with { NameImage = null,
                    ActiveNameImage = keepSnapshot ? profile.NameImage : profile.ActiveNameImage,
                    ActiveNameImageCommand = keepSnapshot ? active!.CommandId : profile.ActiveNameImageCommand };
                changed = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                ApplicationLog.Write("app", $"feature=coop_presence phase=migrate_role_screenshot seat={profile.Seat:N} error={error.GetType().Name}");
            }
        }
        if (changed) SaveProfiles(migrated);
    }

    private void ReplaceProfile(Profile prior, Profile updated) =>
        SaveProfiles(_profiles.Select(profile => ReferenceEquals(profile, prior) ? updated : profile).ToArray());

    private void SaveActiveImage(CoopSelection selection, Guid command, byte[]? image)
    {
        lock (_gate)
        {
            if (Find(selection) is not { } profile || profile.ActiveNameImageCommand == command &&
                image.AsSpan().SequenceEqual(profile.ActiveNameImage)) return;
            byte[]? previousImage = profile.ActiveNameImage;
            Guid previousCommand = profile.ActiveNameImageCommand;
            profile.ActiveNameImage = image;
            profile.ActiveNameImageCommand = command;
            try { SaveProfiles(_profiles); }
            catch
            {
                profile.ActiveNameImage = previousImage;
                profile.ActiveNameImageCommand = previousCommand;
                throw;
            }
        }
    }

    private void ValidateRoleMapping(string accountId, string groupName, bool main, string? soloGroupName, string? standbyGroupName = null)
    {
        var account = CoopRideLaunch.LocalAccounts().FirstOrDefault(item => item.Id == accountId);
        if (account == null) throw new ArgumentException("请选择本机会话。");
        if (!main && _rideRules?.ProvidesAlternateLaunch(groupName) == true) return;
        var groups = CoopRideLaunch.ConfigGroups(account);
        if (!groups.Contains(groupName, StringComparer.Ordinal))
            throw new ArgumentException("请选择本机会话及其实际发车配置组。");
        if (!string.IsNullOrEmpty(standbyGroupName) && _rideRules?.ProvidesAlternateLaunch(standbyGroupName) != true &&
            !groups.Contains(standbyGroupName, StringComparer.Ordinal))
            throw new ArgumentException("请选择该会话的小号占位配置组。");
        if (string.IsNullOrEmpty(soloGroupName)) return;
        if (!groups.Contains(soloGroupName, StringComparer.Ordinal))
            throw new ArgumentException("请选择该会话的单人狗粮批发配置组。");
        if (string.Equals(soloGroupName, groupName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择两个不同的配置组分别用于单人批发和联机发车。");
    }

    private void SaveProfiles(Profile[] profiles)
    {
        string temp = _file + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, profiles);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, _file, overwrite: true);
        }
        finally { File.Delete(temp); }
        _profiles = profiles;
    }

    private static CoopWaitRoomSeat Seat(Profile p) => Seat(p, p.Main ? LocalRole.Main : LocalRole.Alternate);

    private static CoopWaitRoomSeat Seat(Profile p, LocalRole role) => new(p.Name + " · " + p.Uid,
        new(p.Seat, p.Seat, RoomId, p.Seat, role, role == LocalRole.Alternate, "联机狗粮大厅",
            role == LocalRole.Main ? LobbyRoomCategory.Main : LobbyRoomCategory.Alternate, RoleGeneration(p)));

    private static Guid RoleGeneration(Profile profile) => profile.RoleGeneration == Guid.Empty ? profile.Seat : profile.RoleGeneration;

    internal CoopWaitRoomSeat[] ConfiguredSeats()
    {
        lock (_gate) return _profiles.Where(profile => profile.Origin == Origin).Select(Seat).ToArray();
    }

    public IReadOnlyList<CoopWaitRoomSeat> AuthorizedSeats()
    {
        if (!ClientAccessAllowed) return [];
        Profile[] profiles;
        lock (_gate) profiles = _profiles.Where(profile => profile.Origin == Origin).ToArray();
        return profiles.Select(profile => UsesStandby(profile) ? Seat(profile, FrozenLeaseRole(profile)) : Seat(profile)).ToArray();
    }
    private Profile? Find(CoopSelection s)
    {
        lock (_gate) return _profiles.FirstOrDefault(p => p.Origin == Origin && p.Seat == s.Seat &&
            (Seat(p).Selection == s || UsesStandby(p) && Seat(p, LocalRole.Alternate).Selection == s));
    }
    public bool IsAuthorized(CoopSelection s) => ClientAccessAllowed && Find(s) != null;
    public ModuleEntitlement Read(Guid account)
    {
        if (!ClientAccessAllowed) return default;
        lock (_gate) return _profiles.FirstOrDefault(profile => profile.Origin == Origin && profile.Seat == account) is { } profile
            ? new(EntitlementStatus.Granted, RoleGeneration(profile), DateTimeOffset.MaxValue) : default;
    }

    private static object RequireCoopSession() => ClientAccessAllowed && RemoteLink.CoopOwnerSession is { } session ? session :
        throw new HttpRequestException("请登录 SoulLink 远程账号并核验联机权限。", null, HttpStatusCode.Unauthorized);
    internal async Task<CoopOnlineMember[]> MembersAsync(CancellationToken ct)
    {
        string origin = Origin;
        var identity = RequireCoopSession();
        using var reply = await SendOwnerAsync(origin, "owner-seats", null, ct).ConfigureAwait(false);
        reply.EnsureSuccessStatusCode();
        var result = await reply.Content.ReadFromJsonAsync<CoopPresenceRoster>(ct).ConfigureAwait(false);
        if (origin != Origin || identity != RemoteLink.CoopOwnerSession || result?.Room != RoomId || result.Members == null ||
            result.Members.Any(m => m == null || m.Seat == Guid.Empty || string.IsNullOrWhiteSpace(m.Label) ||
            m.Label.Length > 128 || m.Label.Any(char.IsControl) || m.AccountName?.Any(char.IsControl) == true ||
                m.RoomId is { } id && (string.IsNullOrWhiteSpace(id) || id.Length > 128 || id.Any(char.IsControl)) ||
                m.RoomName is { } name && (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name.Any(char.IsControl)) ||
            m.IsMine && (!m.LeaseId.HasValue || m.LeaseId == Guid.Empty) || m.Role is not ("main" or "alternate")) ||
            result.Members.DistinctBy(m => m.Seat).Count() != result.Members.Length) throw new InvalidDataException();
        return result.Members;
    }

    private sealed record OwnerOfflineReply(bool Ok, Guid Room, Guid Seat, Guid LeaseId);

    internal async Task<bool> OfflineOwnedAsync(CoopOnlineMember member, CancellationToken ct)
    {
        if (!member.IsMine || member.LeaseId is not { } lease || lease == Guid.Empty) return false;
        string origin = Origin;
        var owner = RequireCoopSession();
        var local = AuthorizedSeats().FirstOrDefault(item => item.Selection.Seat == member.Seat)?.Selection;
        if (local is not { } selection) return await LeaveAsync().ConfigureAwait(false);
        var gate = RoleGate(selection);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Origin != origin || RemoteLink.CoopOwnerSession != owner) return false;
            if (Find(selection) is { } profile && IsAuthorized(selection) && ReadSlot(selection)?.Online?.Lease == lease)
                RecordManualScheduleStop(selection, profile);
            return await LeaveAsync().ConfigureAwait(false);
        }
        finally { gate.Release(); }

        async Task<bool> LeaveAsync()
        {
            using var reply = await SendOwnerAsync(origin, "owner-offline", member, ct).ConfigureAwait(false);
            if (!reply.IsSuccessStatusCode) return false;
            var receipt = await reply.Content.ReadFromJsonAsync<OwnerOfflineReply>(ct).ConfigureAwait(false);
            if (receipt != new OwnerOfflineReply(true, RoomId, member.Seat, lease) ||
                Origin != origin || RemoteLink.CoopOwnerSession != owner) return false;
            if (local is { } target && ReadSlot(target)?.Online is { } online && online.Lease == lease)
            {
                bool StillCurrent() => Origin == origin && RemoteLink.CoopOwnerSession == owner && ReadSlot(target)?.Online?.Lease == lease;
                await Host.ReconcileOnlineAsync(target, online.CommandId, StillCurrent, ct).ConfigureAwait(false);
            }
            return true;
        }
    }

    private async Task<HttpResponseMessage> SendOwnerAsync(string origin, string action, CoopOnlineMember? target, CancellationToken ct,
        string? before = null, string? search = null, string? outcomeFilter = null, Guid? commandId = null,
        Func<HttpResponseMessage, byte[], object, CancellationToken, Task>? readStream = null,
        object? accountSession = null, HttpClient? transport = null)
    {
        var session = accountSession ?? RequireCoopSession();
        if (!ReferenceEquals(session, RemoteLink.CoopOwnerSession) || origin != Origin) throw new OperationCanceledException(ct);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Guid seat = new(SHA256.HashData(key.ExportSubjectPublicKeyInfo()).AsSpan(0, 16));
        Guid command = commandId ?? Guid.NewGuid();
        var ticket = await RemoteLink.RequestCoopTicketAsync(action, seat, command, target?.Seat, target?.LeaseId, session, transport ?? _http, ct).ConfigureAwait(false);
        return await SendSignedAsync(origin, seat, "alternate", "SoulLink", key, action, command, null, ct,
            ownerTicket: ticket, targetSeat: target?.Seat, targetLease: target?.LeaseId, before: before, search: search,
            outcomeFilter: outcomeFilter, accountSession: session, readStream: readStream, transport: transport).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(Profile p, string action, Guid command, Guid? lease, CancellationToken ct,
        Guid? ride = null, Guid? recipientSeat = null, string? recipientUid = null, int? position = null,
        long? admissionSequence = null, long? observationSequence = null, byte[]? nameImageBase64 = null,
        RideOutcomeReport? rideOutcome = null, LocalRole? effectiveRole = null, bool standbyConfigured = false,
        RunRecordStore.CoopDogfoodGain[]? gains = null, Func<bool>? gainCurrent = null, string? seatObservation = null,
        object? accountSession = null, HttpClient? transport = null, StandaloneJoin? standaloneJoin = null,
        RemoteLink.CoopTicket? onlineTicket = null)
    {
        if (gainCurrent?.Invoke() == false) throw new OperationCanceledException(ct);
        var session = accountSession ?? RequireCoopSession();
        if (action == "offline")
        {
            if (lease is not { } targetLease || targetLease == Guid.Empty)
                throw new InvalidOperationException("缺少要下线的联机席位。");
            return await SendOwnerAsync(p.Origin, "owner-offline",
                new(p.Seat, p.Name, p.Main ? "main" : "alternate", IsMine: true, LeaseId: targetLease),
                ct, commandId: command, accountSession: session, transport: transport).ConfigureAwait(false);
        }
        var ticket = onlineTicket ?? (action is ("online" or "next-role" or "report-gains")
            ? await RemoteLink.RequestCoopTicketAsync(action, p.Seat, command, null, null, session, transport ?? _http, ct).ConfigureAwait(false) : null);
        if (gainCurrent?.Invoke() == false) throw new OperationCanceledException(ct);
        using var key = await OpenRoleKeyAsync(p, session, ct).ConfigureAwait(false);
        var role = effectiveRole ?? (p.Main ? LocalRole.Main : LocalRole.Alternate);
        return await SendSignedAsync(p.Origin, p.Seat, role == LocalRole.Main ? "main" : "alternate", p.Name + " · " + p.Uid,
            key, action, command, lease, ct, ride, recipientSeat, recipientUid, position, admissionSequence,
            observationSequence, nameImageBase64, ticket, rideOutcome: rideOutcome, standbyConfigured: standbyConfigured, accountSession: session,
            gains: gains, gainCurrent: gainCurrent, seatObservation: seatObservation, transport: transport,
            standaloneJoin: standaloneJoin).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendSignedAsync(string origin, Guid seat, string role, string label,
        ECDsa key, string action, Guid command, Guid? lease, CancellationToken ct, Guid? ride = null,
        Guid? recipientSeat = null, string? recipientUid = null, int? position = null, long? admissionSequence = null,
        long? observationSequence = null, byte[]? nameImageBase64 = null, RemoteLink.CoopTicket? ownerTicket = null,
        Guid? targetSeat = null, Guid? targetLease = null, string? before = null, string? search = null, string? outcomeFilter = null,
        RideOutcomeReport? rideOutcome = null, bool standbyConfigured = false, RunRecordStore.CoopDogfoodGain[]? gains = null,
        Func<bool>? gainCurrent = null, object? accountSession = null,
        Func<HttpResponseMessage, byte[], object, CancellationToken, Task>? readStream = null,
        string? seatObservation = null, HttpClient? transport = null, StandaloneJoin? standaloneJoin = null)
    {
        var session = accountSession ?? RequireCoopSession();
        var client = transport ?? _http;
        var ticket = ownerTicket;
        bool refreshed = false;

        void CheckCurrent()
        {
            ct.ThrowIfCancellationRequested();
            bool closingSeat = StandaloneExiting && transport != null && action is ("status" or "owner-offline");
            if (origin != Origin || !ReferenceEquals(session, RemoteLink.CoopOwnerSession) ||
                (!ClientAccessAllowed && !closingSeat) || gainCurrent?.Invoke() == false)
                throw new OperationCanceledException(ct);
        }

        async Task RefreshAsync(string reason)
        {
            CheckCurrent();
            refreshed = true;
            if (ticket != null)
                ticket = await RemoteLink.RequestCoopTicketAsync(action, seat, command, targetSeat, targetLease,
                    session, client, ct).ConfigureAwait(false);
            else
                await RemoteLink.EnsureCoopTimeAsync(RoomId, session, client, refresh: true, ct).ConfigureAwait(false);
            CheckCurrent();
            ApplicationLog.Write("app", $"feature=coop_presence phase=refresh reason={reason} result=ready");
        }

        if (ticket?.NeedsRefresh == true) await RefreshAsync("expiring").ConfigureAwait(false);
        if (ReferenceEquals(_clock, RemoteLink.CoopClock))
        {
            CheckCurrent();
            await RemoteLink.EnsureCoopTimeAsync(RoomId, session, client, refresh: false, ct).ConfigureAwait(false);
        }

        // Preserve the exact seat, command, lease and targets across the one retry.
        // Rebuild the signature, challenge and content from the fresh time and ticket.
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (signature, bodyBytes) = Sign(ticket?.Value);
            using var content = new ByteArrayContent(bodyBytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            CheckCurrent();
            if (ticket?.NearExpiry(_clock.GetUtcNow()) == true)
            {
                if (refreshed) throw new HttpRequestException("联机凭证已临近到期，未发送请求。");
                await RefreshAsync("expiring").ConfigureAwait(false);
                continue;
            }
            using var message = RemoteLink.CreateCoopRoomRequest(RoomId, "/" + action, HttpMethod.Post, session);
            message.Content = content;
            if (readStream != null) message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            if (App.IsCoopClient && (action is "online" or "next-role") &&
                (StandaloneExiting || standaloneJoin != null && !AdmitStandaloneJoin(standaloneJoin, session)))
                throw new OperationCanceledException(ct);
            var response = await client.SendAsync(message, readStream == null ? HttpCompletionOption.ResponseContentRead
                : HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            try
            {
                if (origin != Origin || !ReferenceEquals(session, RemoteLink.CoopOwnerSession))
                    throw new OperationCanceledException(ct);
                if (readStream != null && response.IsSuccessStatusCode &&
                    response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                {
                    await readStream(response, signature, session, ct).ConfigureAwait(false);
                    return response;
                }
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden &&
                    !response.Headers.Contains(CoopPresenceResponse.Header))
                {
                    ApplicationLog.Write("app", $"feature=coop_presence phase=gateway http={(int)response.StatusCode}");
                    throw new HttpRequestException(response.StatusCode == HttpStatusCode.Forbidden
                        ? "当前账号未获联机狗粮授权。" : "请登录 SoulLink 远程账号。", null, response.StatusCode);
                }
                byte[] body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (!response.Headers.TryGetValues(CoopPresenceResponse.Header, out var headers) ||
                    headers.ToArray() is not [string signed] || !CoopPresenceResponse.Verify(_responseKey, RoomId, action,
                        (int)response.StatusCode, signature, body, signed))
                    throw new HttpRequestException("The co-op room response signature could not be verified.");
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    string code = "room";
                    try
                    {
                        code = JsonSerializer.Deserialize<PresenceError>(body, JsonSerializerOptions.Web)?.Error switch
                        {
                            "signature_time_out_of_range" => "clock",
                            "invalid_owner_ticket" => "ticket",
                            "invalid_signature" => "signature",
                            _ => "room"
                        };
                    }
                    catch (JsonException) { }
                    ApplicationLog.Write("app", $"feature=coop_presence phase=verified_response http=401 reason={code}");
                    // Only these authenticated, pre-execution refusals permit a retry.
                    // A timeout, unsigned 401/403, or invalid signature never reaches this branch.
                    bool transient = code == "clock" || (code == "ticket" && ticket != null);
                    if (transient && !refreshed)
                    {
                        response.Dispose();
                        await RefreshAsync(code).ConfigureAwait(false);
                        continue;
                    }
                    if (transient || action is "owner-seats" or "owner-history" or "owner-history-all")
                    {
                        var rejected = new HttpRequestException("联机大厅未接受本次请求。", null, response.StatusCode);
                        rejected.Data["SoulLink.Coop.Rejection"] = code == "ticket" ? "room" : code;
                        throw rejected;
                    }
                }
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        (byte[] Signature, byte[] Body) Sign(string? token)
        {
            long issued = _clock.GetUtcNow().ToUnixTimeSeconds();
            string payload = string.Join("\n", action,RoomId.ToString("N"),seat.ToString("N"),command.ToString("N"),
                lease?.ToString("N") ?? "", issued.ToString(CultureInfo.InvariantCulture), role, label);
            if (ride.HasValue) payload += "\n" + ride.Value.ToString("N");
            if (recipientSeat.HasValue) payload += "\n" + string.Join("\n", recipientSeat.Value.ToString("N"), recipientUid,
                position?.ToString(CultureInfo.InvariantCulture), admissionSequence?.ToString(CultureInfo.InvariantCulture));
            if (seatObservation != null)
                payload += "\n" + seatObservation + "\n" + (position?.ToString(CultureInfo.InvariantCulture) ?? "");
            if (observationSequence.HasValue) payload += "\n" + observationSequence.Value.ToString(CultureInfo.InvariantCulture);
            if (nameImageBase64 != null)
                payload += "\n" + Convert.ToHexStringLower(SHA256.HashData(nameImageBase64));
            if (targetSeat.HasValue && targetLease.HasValue)
                payload += "\n" + targetSeat.Value.ToString("N") + "\n" + targetLease.Value.ToString("N");
            if (action is "owner-history" or "owner-history-all")
                payload += "\n" + (before ?? "") + "\n" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(search ?? ""))) +
                    "\n" + (outcomeFilter ?? "");
            if (rideOutcome != null)
                payload += "\n" + string.Join("\n", rideOutcome.Outcome, rideOutcome.Reason,
                    rideOutcome.Sequence.ToString(CultureInfo.InvariantCulture), rideOutcome.ResponsibleSeat?.ToString("N") ?? "");
            if (gains != null)
                payload += "\n" + GainDigest(gains);
            if (token != null)
                payload += "\n" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
            if (standbyConfigured) payload += "\nstandby";
            byte[] signature = key.SignData(Encoding.UTF8.GetBytes(payload),HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            var request = new {seat,label,role,commandId=command,leaseId=lease,
                publicKey=key.ExportSubjectPublicKeyInfo(), signature, issuedAt=issued, rideId=ride, recipientSeat, recipientUid,
                position, admissionSequence, observationSequence, nameImageBase64, ownerTicket = token, targetSeat, targetLease, before, search, outcomeFilter,
                outcome = rideOutcome?.Outcome, outcomeReason = rideOutcome?.Reason, evidenceSequence = rideOutcome?.Sequence,
                responsibleSeat = rideOutcome?.ResponsibleSeat, standbyConfigured = standbyConfigured ? true : (bool?)null, gains,
                seatObservation};
            return (signature, JsonSerializer.SerializeToUtf8Bytes(request, JsonSerializerOptions.Web));
        }
    }

    public async Task<OnlineReceipt?> SetOnlineAsync(CoopSelection s,OnlineCommand cmd,Func<bool> authorize,CancellationToken ct)
    {
        var gate = WriteGate(s);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await OnlineAsync(s, cmd, authorize, "online", ct).ConfigureAwait(false); }
        finally { gate.Release(); }
    }
    public Task<OnlineReceipt?> ReadOnlineAsync(CoopSelection s,OnlineCommand cmd,Func<bool> authorize,CancellationToken ct) =>
        OnlineAsync(s,cmd,authorize,"status",ct);
    private async Task<OnlineReceipt?> OnlineAsync(CoopSelection s,OnlineCommand cmd,Func<bool> authorize,string action,CancellationToken ct)
    {
        bool joining = action == "online";
        OnlineReceipt NotSent(string reason, OnlineVerdict verdict = OnlineVerdict.Rejected)
        {
            ApplicationLog.Write("app", $"feature=coop_presence phase={action}_preflight seat={s.Seat:N} command={cmd.CommandId:N} result=not_sent reason={reason}");
            return new(RoomId, s.Seat, cmd.CommandId, verdict, Guid.Empty, default, 0, s.RoomCategory);
        }
        if (cmd.Room != RoomId || Find(s) is not {} p || !authorize()) return joining ? NotSent("selection_changed") : null;
        byte[]? image = null;
        object? session = null;
        RemoteLink.CoopTicket? ticket = null;
        if (joining)
        {
            if (!HasUniqueSessionBinding(s))
                return NotSent("session_binding");
            image = _roleImages.Read(ImagePath(p));
            if (image == null || !authorize()) return NotSent(image == null ? "role_image" : "authorization_changed");
            try
            {
                session = RequireCoopSession();
                ticket = await RemoteLink.RequestCoopTicketAsync(action, s.Seat, cmd.CommandId, null, null, session, _http, ct).ConfigureAwait(false);
            }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException or
                InvalidOperationException or OperationCanceledException)
            {
                var status = (error as HttpRequestException)?.StatusCode;
                ApplicationLog.Write("app", $"feature=coop_presence phase=online_ticket seat={s.Seat:N} result=not_sent http={(int?)status} error={error.GetType().Name}");
                return NotSent("ticket", status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? OnlineVerdict.Denied : OnlineVerdict.Rejected);
            }
            if (!authorize() || !ReferenceEquals(session, RemoteLink.CoopOwnerSession)) return NotSent("owner_changed");
            try { SaveActiveImage(s, cmd.CommandId, image); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                ApplicationLog.Write("app", $"feature=coop_presence phase=online_snapshot seat={s.Seat:N} result=not_sent error={error.GetType().Name}");
                return NotSent("snapshot");
            }
            if (!authorize()) return NotSent("authorization_changed");
        }
        var join = App.IsCoopClient && joining
            ? new StandaloneJoin(this, p, s, cmd.CommandId, session!) : null;
        OnlineReceipt? receipt = null;
        try
        {
            using var response = await SendAsync(p, action, cmd.CommandId, null, ct, nameImageBase64: image,
                effectiveRole: s.Role, standbyConfigured: joining && UsesStandby(p) && RoleWindow(p) == null,
                accountSession: session, standaloneJoin: join, onlineTicket: ticket).ConfigureAwait(false);
            receipt = await ReadOnlineReceiptAsync(s, cmd, authorize, action, p, response, ct).ConfigureAwait(false);
            if (joining || !response.IsSuccessStatusCode)
                ApplicationLog.Write("app", $"feature=coop_presence phase={action}_response seat={s.Seat:N} command={cmd.CommandId:N} http={(int)response.StatusCode} verified={receipt != null}");
            return receipt;
        }
        catch (RoleKeyUnavailableException)
        {
            // A preflight failure proves this write wasn't sent, never the fate of a previous write.
            return joining ? NotSent("role_key_unavailable") : null;
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or IOException or
            JsonException or OperationCanceledException or InvalidOperationException or CryptographicException)
        {
            var status = (error as HttpRequestException)?.StatusCode;
            ApplicationLog.Write("app", $"feature=coop_presence phase={action}_request seat={s.Seat:N} command={cmd.CommandId:N} result=unconfirmed http={(int?)status} error={error.GetType().Name}");
            return null;
        }
        finally { join?.Receipt.TrySetResult(receipt); }
    }

    private async Task<OnlineReceipt?> ReadOnlineReceiptAsync(CoopSelection s, OnlineCommand cmd, Func<bool> authorize,
        string action, Profile p, HttpResponseMessage response, CancellationToken ct)
    {
        OnlineReceipt? Unconfirmed(string reason)
        {
            ApplicationLog.Write("app", $"feature=coop_presence phase={action}_receipt seat={s.Seat:N} command={cmd.CommandId:N} result=unconfirmed http={(int)response.StatusCode} reason={reason}");
            return null;
        }

        if (!authorize() || !IsAuthorized(s)) return Unconfirmed("authorization_changed");
        bool gone=action=="status" && response.StatusCode==HttpStatusCode.Gone;
        if (action == "online" && response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Conflict)
        {
            string? code = (await response.Content.ReadFromJsonAsync<PresenceError>(ct).ConfigureAwait(false))?.Error;
            string? terminal = code switch
            {
                "account_frozen" when response.StatusCode == HttpStatusCode.Forbidden => "frozen",
                "admin_offline" when response.StatusCode == HttpStatusCode.Conflict => "admin-offline",
                _ => null,
            };
            if (terminal != null)
                return new(RoomId,s.Seat,cmd.CommandId,OnlineVerdict.Rejected,Guid.Empty,default,0,s.RoomCategory)
                { TerminalReason = terminal };
            if (response.StatusCode == HttpStatusCode.Conflict && code == "effective_role_mismatch")
                return new(RoomId,s.Seat,cmd.CommandId,OnlineVerdict.RoleMismatch,Guid.Empty,default,0,s.RoomCategory);
        }
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new(RoomId,s.Seat,cmd.CommandId,OnlineVerdict.Denied,Guid.Empty,default,0,s.RoomCategory);
        if (action == "status" && response.StatusCode == HttpStatusCode.NotFound &&
            (await response.Content.ReadFromJsonAsync<PresenceError>(ct).ConfigureAwait(false))?.Error == "receipt_not_found")
            return new(RoomId,s.Seat,cmd.CommandId,OnlineVerdict.Rejected,Guid.Empty,default,0,s.RoomCategory);
        if (!gone && !response.IsSuccessStatusCode) return Unconfirmed("unclassified_status");
        var r=await response.Content.ReadFromJsonAsync<Receipt>(ct).ConfigureAwait(false);
        if (r == null) return Unconfirmed("empty_receipt");
        if (r.Seat != p.Seat || r.Room != RoomId || r.CommandId != cmd.CommandId)
            return Unconfirmed("identity_mismatch");
        if (r.LeaseId == Guid.Empty || r.Revision <= 0) return Unconfirmed("invalid_lease");
        if (!authorize() || !IsAuthorized(s)) return Unconfirmed("authorization_changed");
        var now = _clock.GetUtcNow();
        if (!gone && (r.ExpiresAt <= now || r.ExpiresAt > now + MaxLease)) return Unconfirmed("lease_expiry");
        long observed = gone ? Math.Max(r.Revision, r.CurrentRevision ?? 0) : r.Revision;
        bool hasRideFreeze = gone && r.TerminalReason == "frozen" && r.FrozenByRideId is { } frozenRide &&
            frozenRide != Guid.Empty && r.FrozenUntil is { } until && until > now && until <= now.AddHours(25);
        if (action == "online" && RemoteLink.State.SignedIn) _ownerLinked[s.Seat] = r.LeaseId;
        return new OnlineReceipt(r.Room,r.Seat,r.CommandId,gone?OnlineVerdict.LeaseNoLongerCurrent:OnlineVerdict.LeaseConfirmed,
            r.LeaseId,r.ExpiresAt,observed,s.RoomCategory,s.TrustedRoomName)
        {
            CompletedHostRide = gone ? r.CompletedHostRide : null,
            TerminalReason = gone ? r.TerminalReason : null,
            FrozenByRideId = hasRideFreeze ? r.FrozenByRideId : null,
            FrozenUntil = hasRideFreeze ? r.FrozenUntil : null,
        };
    }

    internal Task<bool> OfflineFromCommandAsync(CoopSelection selection, Func<bool> permitted, CancellationToken ct) =>
        OfflineAsync(selection, ct, permitted, alreadyOfflineIsSuccess: true);

    internal async Task<bool> OfflineAsync(CoopSelection s, CancellationToken ct, Func<bool>? permitted = null,
        Guid expectedOnlineCommand = default, Guid offlineCommand = default, bool onlyIdle = false,
        bool alreadyOfflineIsSuccess = false)
    {
        // Manual offline must win even if requested in the gap between release and rejoin.
        // Scheduled/lease-specific callers already carry a compare-and-set command.
        if (expectedOnlineCommand == Guid.Empty)
        {
            var roleGate = RoleGate(s);
            await roleGate.WaitAsync(ct).ConfigureAwait(false);
            try { return await LeaveAsync().ConfigureAwait(false); }
            finally { roleGate.Release(); }
        }
        return await LeaveAsync().ConfigureAwait(false);

        async Task<bool> LeaveAsync()
        {
            s = CurrentLeaseRole(s);
            var gate = WriteGate(s);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                bool Authorized() => !ct.IsCancellationRequested && IsAuthorized(s) && (permitted?.Invoke() ?? true);
                if (Find(s) is not { } profile || !Authorized()) return false;
                bool stopped = expectedOnlineCommand == Guid.Empty && RecordManualScheduleStop(s, profile);
                if (ReadSlot(s)?.Online is not { } online) return alreadyOfflineIsSuccess || stopped;
                if (expectedOnlineCommand != Guid.Empty && online.CommandId != expectedOnlineCommand) return false;
                if (!(onlyIdle ? Host.CancelIdleOnline(s, expectedOnlineCommand) :
                    Host.CancelRoom(s, operatorStopped: expectedOnlineCommand == Guid.Empty))) return false;
                if (online.Status == CoopWriteOutcome.Rejected) return true;

                if (online.Lease == Guid.Empty)
                {
                    if (await Host.ReconcileOnlineAsync(s, online.CommandId, Authorized, ct).ConfigureAwait(false) == CoopWriteOutcome.Rejected)
                        return true;
                    online = ReadSlot(s)?.Online ?? online;
                }
                if (online.Lease == Guid.Empty || !Authorized()) return false;
                using var reply = await SendAsync(profile, "offline", offlineCommand == Guid.Empty ? Guid.NewGuid() : offlineCommand,
                    online.Lease, ct, effectiveRole: s.Role).ConfigureAwait(false);
                if (!reply.IsSuccessStatusCode && reply.StatusCode is not (HttpStatusCode.Conflict or HttpStatusCode.Gone)) return false;
                return await Host.ReconcileOnlineAsync(s, online.CommandId, Authorized, ct).ConfigureAwait(false) == CoopWriteOutcome.Rejected;
            }
            finally { gate.Release(); }
        }
    }

    private SemaphoreSlim WriteGate(CoopSelection selection) => _presenceWrites.GetOrAdd(selection.Seat, _ => new(1, 1));

    private SemaphoreSlim RoleGate(CoopSelection selection) => _roleChanges.GetOrAdd(selection.Seat, _ => new(1, 1));

    private bool RecordManualScheduleStop(CoopSelection selection, Profile profile) => profile.Main
        ? RecordMainRoleManualStop(profile) : RecordAlternateManualStop(selection, profile);

    private RoomState? ReadSlot(CoopSelection selection) =>
        _journal.Read(selection.Account).Rooms.TryGetValue(RoomId, out var slot) &&
        slot.Selection.BindingGeneration == selection.BindingGeneration && slot.Selection.Seat == selection.Seat ? slot : null;

    private long _lastHeartbeat;

    private void QueueHeartbeat()
    {
        lock (_gate)
        {
            if (_heartbeatStopped || _rideRulesSuspended || !ClientAccessAllowed) return;
            var token = _heartbeatLife.Token;
            long now = Environment.TickCount64;
            if (_lastHeartbeat != 0 && now - _lastHeartbeat > 30000)
                ApplicationLog.Write("app", $"feature=coop_presence heartbeat=late elapsed_ms={now - _lastHeartbeat}");
            _lastHeartbeat = now;
            if (_leaseHeartbeatPending.IsCompleted)
                _leaseHeartbeatPending = Task.Run(() => MaintainLeasesAsync(token));
            else
                ApplicationLog.Write("app", "feature=coop_presence heartbeat=busy");
            if (_heartbeatPending.IsCompleted)
            {
                var leases = _leaseHeartbeatPending;
                _heartbeatPending = Task.Run(async () =>
                {
                    await leases.ConfigureAwait(false);
                    await MaintainRuntimeAsync(token).ConfigureAwait(false);
                });
            }
            if (_rideRules != null && _assignmentStream.IsCompleted && RemoteLink.CoopOwnerSession != null)
                _assignmentStream = WatchAssignmentsAsync(_heartbeatLife.Token);
            QueueGainSync();
        }
    }

    internal async Task MaintainPresenceAsync(CancellationToken ct)
    {
        await MaintainLeasesAsync(ct).ConfigureAwait(false);
        await MaintainRuntimeAsync(ct).ConfigureAwait(false);
    }

    private Task MaintainLeasesAsync(CancellationToken ct) => Parallel.ForEachAsync(AuthorizedSeats(), ct,
        async (seat, token) => await MaintainSeatAsync(seat.Selection, token).ConfigureAwait(false));

    private Task MaintainRuntimeAsync(CancellationToken ct) => Parallel.ForEachAsync(AuthorizedSeats(), ct,
        async (seat, token) =>
        {
            bool waiting = await MaintainAssignmentAsync(seat.Selection, token).ConfigureAwait(false);
            if (seat.Selection.Role == LocalRole.Alternate)
                await MaintainAlternateScheduleAsync(seat.Selection, waiting, token).ConfigureAwait(false);
            await MaintainMainRoleWindowAsync(seat.Selection, token).ConfigureAwait(false);
        });

    private async Task MaintainSeatAsync(CoopSelection selection, CancellationToken ct)
    {
        if (_rosterResumes.TryGetValue(selection.Seat, out var resume))
        {
            var role = RoleGate(selection);
            if (!await role.WaitAsync(0, ct).ConfigureAwait(false)) return;
            try
            {
                if (_rosterResumes.TryGetValue(selection.Seat, out var current) && current == resume)
                    await ResumeRosterLockedAsync(resume, ct).ConfigureAwait(false);
            }
            finally { role.Release(); }
            return;
        }
        if (ReadSlot(selection) is not { Online: { } initial } slotSnapshot) return;
        if (selection.Role == LocalRole.Alternate && !slotSnapshot.Canceled && initial.Status == CoopWriteOutcome.Confirmed &&
            Find(selection) is { } guestProfile && ReadAlternatePlan(guestProfile).Failures?.Manual == initial.CommandId)
            ConfirmGuestResume(selection, guestProfile, initial.CommandId);
        void Trace(string result, string reason)
        {
            long remaining = (long)(initial.Until - _clock.GetUtcNow()).TotalSeconds;
            ApplicationLog.Write("app", $"feature=coop_presence phase=renew seat={selection.Seat:N} role={selection.Role} " +
                $"command={initial.CommandId:N} result={result} detail={reason} previous_remaining_s={remaining}");
        }
        if (_rideRules != null && slotSnapshot.PresenceRide is { } ride &&
            (ReadVerifiedRideFailure(selection, ride) is { Stopped: false } || HasPushedRideFailure(ride.Ride))) return;
        if (await ReconcilePushedTerminationAsync(selection, ct).ConfigureAwait(false)) return;
        var gate = WriteGate(selection);
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            if (initial.Status == CoopWriteOutcome.Confirmed && initial.Until - _clock.GetUtcNow() <= RenewBefore)
                Trace("skipped", "write_busy");
            return;
        }
        try
        {
            if (Find(selection) is not { } profile || ReadSlot(selection) is not { Online: { } online } slot) return;
            if (online.Status is not (CoopWriteOutcome.Confirmed or CoopWriteOutcome.Pending or CoopWriteOutcome.Unknown))
            {
                if (profile.ActiveNameImage != null) SaveActiveImage(selection, Guid.Empty, null);
                return;
            }
            bool Authorized() => !ct.IsCancellationRequested && IsAuthorized(selection) &&
                ReadSlot(selection) is { Online: { } current } latest && latest.Canceled == slot.Canceled && current.CommandId == online.CommandId;

            var now = _clock.GetUtcNow();
            if (online.Status != CoopWriteOutcome.Confirmed || online.RecheckRequired || online.Until <= now)
            {
                var state = await Host.ReconcileOnlineAsync(selection, online.CommandId, Authorized, ct).ConfigureAwait(false);
                if (state != CoopWriteOutcome.Confirmed || ReadSlot(selection)?.Online is not { } verified)
                {
                    if (state == CoopWriteOutcome.Rejected && profile.ActiveNameImage != null)
                        SaveActiveImage(selection, Guid.Empty, null);
                    return;
                }
                online = verified;
                now = _clock.GetUtcNow();
            }
            bool linkExisting = RemoteLink.State.SignedIn && _ownerLinked.GetValueOrDefault(selection.Seat) != online.Lease &&
                _ownerRetryAfter.GetValueOrDefault(selection.Seat) <= now;
            if (slot.Canceled || slot.GuestRelease is { Closed: false } release && release.AttemptId == slot.PresenceRide?.Ride ||
                online.Until <= now || (!linkExisting && online.Until - now > RenewBefore) || online.Lease == Guid.Empty ||
                _renewDenied.TryGetValue(selection.Seat, out var deniedLease) && deniedLease == online.Lease || !Authorized()) return;

            // An uncertain renewal is reconciled before issuing any further write.
            if (profile.ActiveNameImageCommand != online.CommandId || profile.ActiveNameImage is not { } image)
            { Trace("skipped", "missing_snapshot"); return; }
            if (RemoteLink.CoopOwnerSession is not { } ownerSession || !Authorized())
            { Trace("skipped", "authorization"); return; }
            if (Host.BeginOnlineRenewal(selection, online) is not { } renewal)
            { Trace("skipped", "lease_changed"); return; }
            try
            {
                bool SameOwner() => Authorized() && ReferenceEquals(ownerSession, RemoteLink.CoopOwnerSession);
                bool SendAllowed() => SameOwner() && Host.MaySendOnlineRenewal(renewal);
                if (!SendAllowed()) { Trace("skipped", "owner_or_lease_changed"); return; }
                if (linkExisting) _ownerRetryAfter[selection.Seat] = now.AddMinutes(2);
                using var reply = await SendAsync(profile, "online", Guid.NewGuid(), online.Lease, ct, nameImageBase64: image,
                    effectiveRole: selection.Role, gainCurrent: SendAllowed, accountSession: ownerSession).ConfigureAwait(false);
                if (reply.IsSuccessStatusCode)
                {
                    if (RemoteLink.State.SignedIn) _ownerLinked[selection.Seat] = online.Lease;
                    var outcome = await Host.ReconcileOnlineRenewalAsync(renewal, SameOwner, ct).ConfigureAwait(false);
                    Trace(outcome.ToString(), "readback");
                }
                else
                {
                    Trace("failed", $"http_{(int)reply.StatusCode}");
                    Host.EndOnlineRenewal(renewal);
                    if (reply.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                        _renewDenied[selection.Seat] = online.Lease;
                    await Host.ReconcileOnlineAsync(selection, online.CommandId, SameOwner, ct).ConfigureAwait(false);
                }
            }
            finally { Host.EndOnlineRenewal(renewal); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or JsonException or
            CryptographicException or OperationCanceledException or InvalidOperationException)
        {
            Trace("unknown", ex.GetType().Name);
        }
        finally { gate.Release(); }
    }
    public Task<DepartureReceipt?> RequestDepartureAsync(CoopSelection s, DepartureCommand cmd, Func<bool> authorize,CancellationToken ct) => Task.FromResult<DepartureReceipt?>(null);
    public Task<DepartureReceipt?> ReadDepartureAsync(CoopSelection s,DepartureCommand cmd,CancellationToken ct) => Task.FromResult<DepartureReceipt?>(null);
    public Task<RunnerReply> StartNativeAsync(NativeCommand cmd, Func<bool> authorize,CancellationToken ct) => Task.FromResult(RunnerReply.RejectedNeverExecuted);
    public Task<NativeEvidence?> ReadNativeAsync(NativeCommand cmd,CancellationToken ct) => Task.FromResult<NativeEvidence?>(null);
    internal async Task StopHeartbeatAsync()
    {
        Task pending;
        lock (_gate)
        {
            _heartbeatStopped = true;
            pending = Task.WhenAll(_pushWork.Values.Concat(_prohibitionWork.Values).Concat(_hostedRideChecks.Values.Select(check => (Task)check.Result))
                .Append(_leaseHeartbeatPending).Append(_heartbeatPending).Append(_gainWork).Append(_assignmentStream));
        }
        _heartbeat?.Dispose();
        AccountStateCenter.AccountChanged -= OnHostRuntimeChanged;
        RunRecordStore.LiveCoopProhibitionRecorded -= OnLiveCoopProhibitionRecorded;
        RunRecordStore.LiveCoopHostSeatChanged -= OnLiveCoopHostSeatChanged;
        await _heartbeatLife.CancelAsync().ConfigureAwait(false);
        try { await pending.ConfigureAwait(false); }
        catch (OperationCanceledException) when (_heartbeatLife.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_gate) _heartbeatStopped = true;
        _heartbeat?.Dispose();
        AccountStateCenter.AccountChanged -= OnHostRuntimeChanged;
        RunRecordStore.LiveCoopProhibitionRecorded -= OnLiveCoopProhibitionRecorded;
        RunRecordStore.LiveCoopHostSeatChanged -= OnLiveCoopHostSeatChanged;
        _heartbeatLife.Cancel();
        _http.Dispose();
        _heartbeatLife.Dispose();
    }
}
