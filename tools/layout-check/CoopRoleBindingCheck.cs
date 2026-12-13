using System.IO;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SoulLink;
using SoulLink.CoopDogfood.Native;
using SoulLink.Models;
using SoulLink.Plugins.CoopDogfood;
using SoulLink.Services;
using SoulLink.Views;

var root = Directory.CreateTempSubdirectory("sl-coop-binding-");
Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
const string uid = "123456789";
var old = new Account { UserName = "fixture-" + Guid.NewGuid().ToString("N") };
var current = new Account { UserName = old.UserName };
var config = App.Config;
config.Settings.ServerBaseUrl = "fixture";
config.Accounts.Add(old);
try
{
    var groups = root.CreateSubdirectory("User/ScriptGroup");
    foreach (var group in new[] { "old", "launch", "solo", "standby" })
        File.WriteAllText(Path.Combine(groups.FullName, group + ".json"), "[]");
    BgiDataCenter.SetPath(old.UserName, Path.Combine(root.FullName, "BetterGI.exe"), save: false);
    var encoder = new PngBitmapEncoder();
    encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32,
        null, new byte[] { 0, 0, 0, 255 }, 4)));
    using var png = new MemoryStream();
    encoder.Save(png);
    CoopPresenceAccess Open() => new(root.FullName, TimeProvider.System, new HttpClientHandler(), startHeartbeat: false);
    using var access = Open();
    var seat = access.AddProfile("demo", uid, true, old.Id, "old", false, null, "", png.ToArray());
    Check(RemoteLink.CoopOwnerSession == null, "fixture has no remote account or HTTP activity");
    foreach (var _ in Enumerable.Range(0, 2))
    {
        var rejected = Guid.NewGuid();
        Check(await access.JoinOnlineAsync(seat.Selection, rejected, () => true, default) == CoopWriteOutcome.Denied &&
            access.Host.ReadOnline(seat.Selection, rejected) == CoopWriteOutcome.Denied,
            "unauthorized ticket before a write is a settled refusal and does not trap later manual joins");
    }
    var image = access.ReadRoleImage(seat.Selection)!;
    var binding = CoopRoleBinding.Find(access, uid)!;
    var target = new CoopRoleSettings("demo", uid, true, current.Id, "launch", false, null, "solo", "standby");
    Check(!binding.CanRecover && CoopRoleBinding.Find(access, "999999999") == null, "existing and new UIDs");
    old.RdpHost = "remote.invalid";
    Check(!binding.CanRecover, "filtered accounts are still bound");
    old.RdpHost = "";
    Check(AccountConfigurationRemoval.Detach(config, old), "remove old connection");
    config.Accounts.Add(current);
    Check(binding.CanRecover, "same login, different connection ID");
    Check(!(binding with { Settings = binding.Settings with { LocalAccountId = PrimarySessionRemote.AccountId } }).CanRecover,
        "reserved primary session");
    Check((binding with { Settings = binding.Settings with { LocalAccountId = "" } }).CanRecover, "detached role");

    Task Bind(CoopRoleSettings settings) => binding.RebindAsync(access, settings, null, CancellationToken.None);
    config.Accounts.Add(old);
    await Reject(() => Bind(target), "old account restored while confirming");
    config.Accounts.Remove(old);
    await Reject(() => Bind(target with { GroupName = "missing" }), "invalid group");
    await Reject(() => Bind(target with { Uid = "999999999" }), "wrong UID");
    config.Settings.ServerBaseUrl = "other";
    Check(CoopRoleBinding.Find(access, uid) == null, "different origin");
    await Reject(() => Bind(target), "origin changed while confirming");
    config.Settings.ServerBaseUrl = "fixture";

    var journal = CoopRoomJournal.OpenJournal(root.FullName);
    var s = seat.Selection;
    void SetOnline(OnlineSlot? online)
    {
        var state = journal.Read(s.Account);
        Check(journal.TrySave(s.Account, state.Revision, state with
        {
            Revision = state.Revision + 1, Rooms = state.Rooms.SetItem(s.Room, new RoomState(s, online))
        }), "write test journal");
    }
    SetOnline(new(Guid.NewGuid(), CoopWriteOutcome.Pending, Guid.Empty, default, 0));
    await Reject(() => Bind(target), "pending online command");
    SetOnline(new(Guid.NewGuid(), CoopWriteOutcome.Confirmed, Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(2), 1));
    await Reject(() => Bind(target), "active or unverified lease");
    SetOnline(null);
    Check(access.ReadRoleSettings(s) == binding.Settings, "rejections leave the old profile intact");
    await Bind(target);
    await Reject(() => Bind(target), "stale confirmation");
    using var reopened = Open();
    Check(reopened.ConfiguredSeats().Single() == seat && reopened.ReadRoleSettings(s) == target, "persistent seat and new groups");
    Check(image.Length > 0 && image.SequenceEqual(reopened.ReadRoleImage(s)!), "preserve existing image");
    var other = reopened.AddProfile("other", "999999999", false, "", "", false, null, null, image);
    var detached = CoopRoleBinding.Find(reopened, "999999999")!;
    await Reject(() => detached.RebindAsync(reopened, target with { Uid = "999999999" }, image, default), "occupied target");
    Check(reopened.ReadRoleSettings(other.Selection)?.LocalAccountId == "", "no binding stolen");
    var free = new Account { UserName = old.UserName + "-free" };
    config.Accounts.Add(free);
    BgiDataCenter.SetPath(free.UserName, Path.Combine(root.FullName, "BetterGI.exe"), save: false);
    try
    {
        var alternate = detached.Settings with { LocalAccountId = free.Id, GroupName = "standby" };
        File.Delete(reopened.RoleImagePath(other.Selection)!);
        await Reject(() => detached.RebindAsync(reopened, alternate, null, default), "missing image");
        await detached.RebindAsync(reopened, alternate, image, default);
        Check(reopened.ReadRoleSettings(other.Selection) == alternate && reopened.HasRoleImage(other.Selection),
            "restore detached alternate with replacement screenshot");
    }
    finally { BgiDataCenter.Invalidate(free.UserName); }
    Console.WriteLine("PASS co-op role recovery after RDP account removal and recreation");
}
finally
{
    BgiDataCenter.Invalidate(old.UserName);
    root.Delete(recursive: true);
}

static void Check(bool condition, string detail)
{
    if (!condition) throw new InvalidOperationException(detail);
}

static async Task Reject(Func<Task> action, string detail)
{
    try { await action(); }
    catch (Exception error) when (error is InvalidOperationException or ArgumentException) { return; }
    throw new InvalidOperationException("Expected refusal: " + detail);
}
