namespace SoulLink.CoopSeat;

internal readonly record struct WorldPoint(double X, double Y)
{
    public double DistanceTo(WorldPoint other) => double.Hypot(X - other.X, Y - other.Y);
}
