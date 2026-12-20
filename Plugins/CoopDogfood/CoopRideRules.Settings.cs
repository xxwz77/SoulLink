using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed partial class CoopRideRules
{
    internal const string IndependentGuestGroup = "@soullink/independent-guest";
    internal enum RideExecutor { BetterGi, IndependentGuest }

    // The independent marker is not a file name. Older independent bindings may still name a BGI group.
    internal static bool IsStandbyGroupAvailable(string group, bool independent, Func<string, bool> hasBgiGroup) =>
        group == IndependentGuestGroup ? independent :
        CoopRideLaunch.ValidGroupName(group) && (independent || hasBgiGroup(group));

    internal static string? GuestExecutionFailure(string state, IReadOnlySet<string> observations, Exception error)
    {
        if (state is not ("" or "ready") || error.GetBaseException() is OperationCanceledException ||
            observations.Contains("guest-join-timeout")) return null;
        if (state == "") return "guest-start-failed";
        return observations.Contains("guest-entered") ? "guest-route-failed" : "guest-executor-failed";
    }

    private const string Script = "ArtifactsGroupPurchasing";
    private const string LegacyRideScript = "SoulLinkCoop_ArtifactsGroupPurchasing_283";
    private const string PriorRideScript = "SoulLinkCoop_ArtifactsGroupPurchasing_283_RosterPng";
    private const string GuestReadyRideScript = "SoulLinkCoop_ArtifactsGroupPurchasing_283_GuestReady";
    private const string RideScript = "SoulLinkCoop_ArtifactsGroupPurchasing_283_Outcomes";
    private const string RideScriptPrefix = "SoulLinkCoop_ArtifactsGroupPurchasing_";

    private static bool IsRideScript(string? folder) => folder is
        Script or LegacyRideScript or PriorRideScript or GuestReadyRideScript or RideScript ||
        folder is not null && folder.Length == RideScriptPrefix.Length + 24 &&
        folder.StartsWith(RideScriptPrefix, StringComparison.Ordinal) &&
        folder.AsSpan(RideScriptPrefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0;

    private static CoopRideMember? FindOwnMember(Guid ownSeat, IReadOnlyList<CoopRideMember> members)
    {
        if (members.Count != 4 || members.Any(m => m == null || m.Seat == Guid.Empty ||
            m.Uid is not { Length: >= 9 and <= 10 } || !m.Uid.All(char.IsAsciiDigit) ||
            string.IsNullOrWhiteSpace(m.Name) || m.Name.Length > 40 || m.Name.Any(char.IsControl)) ||
            members.DistinctBy(m => m.Seat).Count() != 4 || members.DistinctBy(m => m.Uid).Count() != 4 ||
            !members.Select(m => m.Position).Order().SequenceEqual(new[] { 1, 2, 3, 4 }))
            return null;
        return members.SingleOrDefault(m => m.Seat == ownSeat);
    }

    internal static RideExecutor? SelectRideExecutor(string group, bool independentGuest, Guid ownSeat,
        IReadOnlyList<CoopRideMember> members)
    {
        if (independentGuest)
        {
            if (FindOwnMember(ownSeat, members) is not { } member) return null;
            if (member.Position >= 2) return RideExecutor.IndependentGuest;
        }
        return string.Equals(group, IndependentGuestGroup, StringComparison.Ordinal) ? null : RideExecutor.BetterGi;
    }

    private static bool Set(JsonObject node, string key, string value)
    {
        if (node[key] is JsonValue current && current.TryGetValue<string>(out var saved) && saved == value) return false;
        node[key] = value;
        return true;
    }

    private static bool FillRideSettings(JsonObject settings, CoopRideMember mine, IReadOnlyList<CoopRideMember> members)
    {
        bool changed = Set(settings, "groupMode", "按照下列配置自动进入并运行");
        changed |= Set(settings, "runningOrder", "1");
        changed |= Set(settings, "yourIndex", mine.Position.ToString(CultureInfo.InvariantCulture));
        foreach (var member in members)
        {
            changed |= Set(settings, $"p{member.Position}UID", member.Uid);
            changed |= Set(settings, $"p{member.Position}Name", member.Name);
        }
        return changed;
    }

    internal static bool TryPrepare(byte[] bytes, Guid ownSeat, IReadOnlyList<CoopRideMember> members, out byte[] updated)
    {
        updated = [];
        if (FindOwnMember(ownSeat, members) is not { } mine) return false;
        try
        {
            var utf8 = bytes.AsSpan();
            if (utf8.StartsWith(Encoding.UTF8.Preamble)) utf8 = utf8[Encoding.UTF8.Preamble.Length..];
            var group = JsonNode.Parse(utf8, new JsonNodeOptions { PropertyNameCaseInsensitive = true });
            if (group?["projects"] is not JsonArray projects) return false;
            var scripts = projects.OfType<JsonObject>().Where(p => IsRideScript(p["folderName"]?.GetValue<string>())).ToArray();
            if (scripts.Length != 1 || scripts[0]["jsScriptSettingsObject"] is not JsonObject settings) return false;
            bool changed = Set(scripts[0], "folderName", Script);
            changed |= FillRideSettings(settings, mine, members);
            updated = changed ? JsonSerializer.SerializeToUtf8Bytes(group, new JsonSerializerOptions { WriteIndented = true }) : bytes;
            return true;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            return false;
        }
    }

    internal static string? BuildIndependentGuestRequest(CoopGuestLaunchConfiguration configuration, Guid ownSeat,
        IReadOnlyList<CoopRideMember> members, bool watch, byte[]? template = null)
    {
        if (FindOwnMember(ownSeat, members) is not { Position: >= 2 and <= 4 } mine) return null;
        var settings = new JsonObject { ["usingCharacter"] = configuration.UsingCharacter };
        FillRideSettings(settings, mine, members);
        return JsonSerializer.Serialize(new
        {
            Root = "",
            Seat = mine.Position,
            Self = mine.Uid,
            Host = "",
            Members = Array.Empty<string>(),
            Avatar = "",
            Routes = Array.Empty<string>(),
            MatchImage = template,
            Settings = settings.ToJsonString(),
            NotifyLaunch = true,
            Watch = watch
        });
    }
}
