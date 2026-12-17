namespace SoulLink.Services;

public static partial class TickHub
{
    internal static void StepForTest()
    {
        lock (Gate)
        {
            _timer!.Change(-1, -1);
            Advance(_generation, _ticks + 1);
        }
        Pump(_generation);
    }
}
