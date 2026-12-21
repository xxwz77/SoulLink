using System;
using System.IO;

namespace SoulLink.CoopSeat;

// One instance per route and assignment. Older workers signalled only arrival
// at a group of pots and the end of its pickup. Never advance those workers
// past an unobserved arrival, pickup, or route end.
internal sealed class PotSyncPlan(string route, bool sl = false)
{
    private readonly string[] points = (route switch
    {
        "07" => $"tp_1 fight_1 fight_2 loot_2 tp_{(sl ? 6 : 7)} fight_3 fight_4 loot_4 end",
        "08" => "tp_1 fight_1 fight_2 loot_2 fight_3 fight_4 loot_4 fight_5 fight_6 loot_6 " +
                "fight_7 fight_8 loot_8 fight_9 fight_10 loot_10 fight_11 loot_11 " +
                "fight_12 fight_13 loot_13 fight_14 fight_15 loot_15 end",
        "09" => $"tp_1 fight_1 fight_2 loot_2 tp_{(sl ? 4 : 5)} fight_3 fight_4 loot_4 end",
        "10" when sl => "tp_1 fight_1 fight_2 loot_2 tp_5 fight_3 fight_4 loot_4 fight_5 fight_6 loot_6 end",
        "10" => "tp_1 fight_1 fight_2 loot_2 fight_3 fight_4 loot_4 tp_11 fight_5 fight_6 loot_6 end",
        _ => throw new InvalidDataException()
    }).Split(' ');

    private int index;
    private bool compact;
    private string? lastTeleport;

    internal string[] Accept(string point)
    {
        if (index >= points.Length) throw new InvalidDataException();
        if (index == 0) compact = !sl && point == route + "/fight_1";
        // Replaying the current leg after getting stuck doesn't move the team back.
        if (!compact && point == lastTeleport) return [];

        string next = points[index];
        bool teleport = next.StartsWith("tp_", StringComparison.Ordinal);
        bool pairedFight = next.StartsWith("fight_", StringComparison.Ordinal) &&
            index > 0 && points[index - 1].StartsWith("fight_", StringComparison.Ordinal);
        int observed = compact && (teleport || pairedFight) ? index + 1 : index;
        if (point != route + "/" + points[observed]) throw new InvalidDataException();
        if (teleport) lastTeleport = route + "/" + next;
        bool expand = observed != index;
        index = observed + 1;
        return expand ? [route + "/" + next, point] : [point];
    }
}
