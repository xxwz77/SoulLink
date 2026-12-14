namespace SoulLink.CoopSeat;

internal sealed record SeatMapLayer(string Area, string Arrival, string Name)
{
    internal static readonly SeatMapLayer ScepterHall = new("guest3", "LayeredMap_3270501", "赤王陵东部·权杖厅");
}
