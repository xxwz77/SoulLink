using System.Text;
using System.Text.Json;
using SoulLink.CoopSeat;
using SoulLink.Plugins.CoopDogfood;
using SoulLink.Services;

string root = Path.Combine(Path.GetFullPath(args.Single()), "fixture");
Directory.CreateDirectory(root);
var bgi = Path.Combine(root, "BetterGI");
var data = Path.Combine(root, "SoulLink", "data");
Directory.CreateDirectory(bgi);
var groupFile = Path.Combine(bgi, "existing-group.json");
var groupJson = """
    {"projects":[{"folderName":"SoulLinkCoop_ArtifactsGroupPurchasing_283","jsScriptSettingsObject":{"usingCharacter":"4"}}]}
    """;
var groupBytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(groupJson)).ToArray();
File.WriteAllBytes(groupFile, groupBytes);

var configurations = new CoopGuestLaunchConfiguration[12];
Parallel.For(0, configurations.Length, i =>
{
    configurations[i] = CoopGuestLaunchConfiguration.ReadOrCreate(data, "session/one");
});
var first = configurations[0];
var second = CoopGuestLaunchConfiguration.ReadOrCreate(data, "session/two");
Require(first.FilePath.StartsWith(data + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
    first.FilePath != second.FilePath && configurations.All(c => c == first) && first.UsingCharacter == "",
    "Concurrent first-use creates one default per session under SoulLink data.");
Require(Directory.GetFiles(Path.GetDirectoryName(first.FilePath)!).Length == 2,
    "No unfinished temporary files remain after concurrent first-use.");
File.WriteAllText(first.FilePath, """{"usingCharacter":"2"}""", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
first = CoopGuestLaunchConfiguration.ReadOrCreate(data, "session/one");
Require(first.UsingCharacter == "2" && CoopGuestLaunchConfiguration.ReadOrCreate(data, "session/two") == second,
    "The BOM and a customized character are accepted without altering another session's defaults.");

CoopRideMember[] members = Enumerable.Range(1, 4)
    .Select(i => new CoopRideMember(Guid.NewGuid(), $"11111111{i}", $"队友{i}", i)).Reverse().ToArray();
string independentGroup = CoopRideRules.IndependentGuestGroup;
static bool NoBgiLookup(string group) => throw new Exception($"Unexpected BetterGI group lookup: {group}");
Require(CoopRideRules.IsStandbyGroupAvailable(independentGroup, true, NoBgiLookup) &&
    CoopRideRules.IsStandbyGroupAvailable("legacy-group", true, NoBgiLookup),
    "Scheduled standby accepts both lightweight bindings without requiring a BetterGI group.");
Require(!CoopRideRules.IsStandbyGroupAvailable(independentGroup, false, NoBgiLookup) &&
    !CoopRideRules.IsStandbyGroupAvailable("", true, NoBgiLookup) &&
    !CoopRideRules.IsStandbyGroupAvailable(independentGroup + "/other", true, NoBgiLookup),
    "A disabled lightweight executor, absent binding or unrelated path cannot enable scheduled standby.");
Require(CoopRideRules.IsStandbyGroupAvailable("existing-group", false, group => group == "existing-group") &&
    !CoopRideRules.IsStandbyGroupAvailable("missing-group", false, group => group == "existing-group"),
    "Scheduled BetterGI standby still requires the selected group on the current account.");
Require(CoopRideRules.SelectRideExecutor(independentGroup, true, members[0].Seat, members) == CoopRideRules.RideExecutor.IndependentGuest &&
    CoopRideRules.SelectRideExecutor("legacy-group", true, members[0].Seat, members) == CoopRideRules.RideExecutor.IndependentGuest &&
    CoopRideRules.SelectRideExecutor("legacy-group", true, members[^1].Seat, members) == CoopRideRules.RideExecutor.BetterGi &&
    CoopRideRules.SelectRideExecutor("legacy-group", false, members[0].Seat, members) == CoopRideRules.RideExecutor.BetterGi,
    "The independent setting affects only guests, including profiles that still have their legacy group.");
Require(CoopRideRules.SelectRideExecutor(independentGroup, true, members[^1].Seat, members) == null &&
    CoopRideRules.SelectRideExecutor(independentGroup, false, members[0].Seat, members) == null &&
    CoopRideRules.SelectRideExecutor(independentGroup, true, Guid.Empty, members) == null,
    "The logical group can never dispatch BetterGI, even after the setting changes or on an invalid seat.");
Require(GuestDispatch.SelectOperation(true, true, true) == GuestDispatch.RestartScript &&
    GuestDispatch.SelectOperation(true, false, true) == GuestDispatch.Script &&
    GuestDispatch.SelectOperation(true, true, false) == GuestDispatch.Script &&
    GuestDispatch.SelectOperation(false, false, true) == GuestDispatch.V2 &&
    GuestDispatch.SelectOperation(false, true, true) == GuestDispatch.V2,
    "Only an opted-in account and an executor supporting both capabilities can restart a guest.");
foreach (var member in members.Where(m => m.Position > 1))
{
    string? request = CoopRideRules.BuildIndependentGuestRequest(first, member.Seat, members, watch: true);
    var job = JsonSerializer.Deserialize<Job>(request ?? throw new Exception("Expected a guest request."))!;
    Require(job.Root == "" && job.Seat == member.Position && job.Self == member.Uid && job.NotifyLaunch && job.Watch &&
        GuestDispatch.Accepts(GuestDispatch.RestartScript, job) && !job.RestartGuest &&
        !GuestDispatch.Accepts(GuestDispatch.RestartScript, job with { Seat = 1 }) &&
        !GuestDispatch.Accepts(GuestDispatch.RestartScript, job with { TestGuest = true }) &&
        !GuestDispatch.Accepts(GuestDispatch.RestartScript, job with { ExitOnly = true }) &&
        !GuestDispatch.Accepts(GuestDispatch.RestartScript, job with { Solo = true }) &&
        GuestDispatch.Accepts(GuestDispatch.Script, job) && GuestDispatch.Accepts(GuestDispatch.V2, job) &&
        !GuestDispatch.Accepts(GuestDispatch.V1, job) && job.ModuleScript == null,
        "A real guest request must work with both the module script and the previous v2 worker.");
    using var settings = JsonDocument.Parse(job.Settings);
    Require(settings.RootElement.GetProperty("usingCharacter").GetString() == "2" &&
        settings.RootElement.GetProperty("yourIndex").GetString() == member.Position.ToString(),
        "Run settings use the session character and authoritative guest position.");
    foreach (var passenger in members)
        Require(settings.RootElement.GetProperty($"p{passenger.Position}UID").GetString() == passenger.Uid &&
            settings.RootElement.GetProperty($"p{passenger.Position}Name").GetString() == passenger.Name,
            "The signed worker receives the authoritative roster for this ride.");
}
Require(File.ReadAllText(first.FilePath) == """{"usingCharacter":"2"}""" &&
    File.ReadAllText(second.FilePath) == "{\"usingCharacter\":\"\"}\n",
    "The in-memory roster never persists in either configuration.");
Require(File.ReadAllBytes(groupFile).SequenceEqual(groupBytes), "Preparing a lightweight guest leaves the BGI group untouched.");
Require(CoopRideRules.BuildIndependentGuestRequest(first, members[^1].Seat, members, false) == null &&
    CoopRideRules.BuildIndependentGuestRequest(first, Guid.Empty, members, false) == null &&
    CoopRideRules.BuildIndependentGuestRequest(first, members[0].Seat, [..members.Take(3), members[0]], false) == null,
    "The independent operation rejects 1P, missing seats and duplicate assignments.");
var duplicatedUid = members.ToArray();
duplicatedUid[1] = duplicatedUid[1] with { Uid = duplicatedUid[0].Uid };
Require(CoopRideRules.BuildIndependentGuestRequest(first, members[0].Seat, duplicatedUid, false) == null,
    "Duplicate player UIDs are rejected.");

Require(CoopRideRules.TryPrepare(groupBytes, members[^1].Seat, members, out var prepared),
    "The legacy group alias still prepares for the host.");
using (var preparedJson = JsonDocument.Parse(prepared))
{
    var project = preparedJson.RootElement.GetProperty("projects")[0];
    Require(project.GetProperty("folderName").GetString() == "ArtifactsGroupPurchasing" &&
        project.GetProperty("jsScriptSettingsObject").GetProperty("usingCharacter").GetString() == "4" &&
        project.GetProperty("jsScriptSettingsObject").GetProperty("p1UID").GetString() == members[^1].Uid,
        "BetterGI group preparation preserves existing user settings and fills the same roster.");
}
Require(CoopRideRules.TryPrepare(prepared, members[^1].Seat, members, out var same) && ReferenceEquals(same, prepared),
    "Repreparing the same BetterGI group preserves the exact output bytes.");

foreach (string invalid in new[]
{
    """{"usingCharacter":"5"}""", """{"usingCharacter":null}""", """{"usingCharacter":"2","usingCharacter":"3"}""",
    """{"usingCharacter":"2","script":"example.js"}""", """{"p2UID":"111111112"}""", "[]", "{",
    new string(' ', 1025)
})
{
    File.WriteAllText(first.FilePath, invalid);
    try
    {
        CoopGuestLaunchConfiguration.ReadOrCreate(data, "session/one");
        throw new Exception("An invalid configuration was accepted.");
    }
    catch (Exception e) when (e is InvalidDataException or JsonException) { }
    Require(File.ReadAllText(first.FilePath) == invalid, "An invalid configuration remains available for correction.");
}
var events = new HashSet<string>();
var failed = new InvalidOperationException();
Require(CoopRideRules.GuestExecutionFailure("", events, new TimeoutException()) == "guest-start-failed" &&
    CoopRideRules.GuestExecutionFailure("ready", events, failed) == "guest-executor-failed",
    "A verified execution failure is reportable even before dispatch.");
events.Add("guest-entered");
Require(CoopRideRules.GuestExecutionFailure("ready", events, failed) == "guest-route-failed" &&
    CoopRideRules.GuestExecutionFailure("positioned:2", events, failed) == null &&
    CoopRideRules.GuestExecutionFailure("left:3", events, failed) == null &&
    CoopRideRules.GuestExecutionFailure("ready", events, new OperationCanceledException()) == null,
    "An interrupted route is distinct from an occupied seat, return to solo, or cancellation.");
events.Clear();
events.Add("guest-join-timeout");
Require(CoopRideRules.GuestExecutionFailure("ready", events, failed) == null,
    "Ordinary application timeout cannot cancel the other seats or count against the guest.");
Console.WriteLine("Coop independent guest launch checks passed.");

static void Require(bool condition, string description)
{
    if (!condition) throw new Exception(description);
}

namespace SoulLink.Services
{
    internal sealed record CoopRideMember(Guid Seat, string Uid, string Name, int Position, byte[]? NameImageBase64 = null);

    internal static class CoopRideLaunch
    {
        // Like the desktop filename check, reject the slash in the lightweight executor's logical ID.
        internal static bool ValidGroupName(string value) =>
            !string.IsNullOrWhiteSpace(value) && value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }
}
