using System.Text.Json;
using System.Text.Json.Nodes;

namespace SoulLink.CoopSeat;

// Offline geometry is the branch on which map recognition succeeds. Keep
// exception policies in the report and the original bytes in the common
// parser. Never feed this projection back to the executor.
internal static partial class SeatRoute
{
    internal static SeatWaypoint[] ParseNavFile(byte[] bytes, out bool conditional, Action<int>? inspect,
        out int[] recognitionRetries)
    {
        using var document = Document(bytes);
        var root = document.RootElement;
        var positions = root.GetProperty("positions");
        JsonObject? view = null;
        List<int> retries = [];
        int i = -1;
        foreach (var entry in positions.EnumerateArray())
        {
            i++;
            if (!entry.TryGetProperty("point_ext_params", out var ext) || ext.ValueKind != JsonValueKind.Object)
                continue;
            // Only an explicit retry of recognition on unknown position, with
            // no timing, movement, secondary tag, or other policy is inert
            // on the success branch. Leave all other cases to ReadBgi.
            if (ext.EnumerateObject().Any(p => p.Name != "misidentification" &&
                    !(p.Name is "description" or "monster_tag" && p.Value.ValueKind == JsonValueKind.String &&
                      p.Value.GetString() == "")) ||
                !ext.TryGetProperty("misidentification", out var rule) ||
                rule.ValueKind != JsonValueKind.Object || rule.EnumerateObject().Count() != 3 ||
                !rule.TryGetProperty("type", out var kinds) || kinds.ValueKind != JsonValueKind.Array ||
                kinds.GetArrayLength() != 1 || kinds[0].ValueKind != JsonValueKind.String ||
                kinds[0].GetString() != "unrecognized" ||
                !rule.TryGetProperty("handling_mode", out var mode) || mode.ValueKind != JsonValueKind.String ||
                mode.GetString() != "mapRecognition" ||
                !rule.TryGetProperty("arrival_time", out var delay) || delay.ValueKind != JsonValueKind.Number ||
                !delay.TryGetInt32(out var value) || value != 0) continue;
            view ??= root.Deserialize<JsonObject>()!;
            view["positions"]![i]!.AsObject().Remove("point_ext_params");
            retries.Add(entry.GetProperty("id").GetInt32());
        }
        recognitionRetries = [.. retries];
        return ParseOriginal(view == null ? root : JsonSerializer.SerializeToElement(view),
            bytes, "", out conditional, inspect);
    }
}
