namespace SoulLink.CoopSeat;

internal sealed record PotMinimapPatch(string Image, string Layer, string Area,
    double Left, double Top, double ScaleX, double ScaleY, int Width, int Height)
{
    internal const string FileName = "PotsMinimap.zip";
    internal const string IndexName = "minimap.json";
}
