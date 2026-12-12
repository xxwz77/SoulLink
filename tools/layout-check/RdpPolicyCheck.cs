using static SoulLink.Services.RdpGroupPolicy;

static void Require(bool valid)
{
    if (!valid) throw new InvalidOperationException("Unexpected policy result.");
}

var original = Items.ToDictionary(item => item.Name, item => (int?)null);
original["MaxInstanceCount"] = 10;
original["DWMFRAMEINTERVAL"] = 15;
original["MaxMonitors"] = 99; // Preserve a value outside the local editor's range.
original["SelectTransport"] = 1;
Require((await ApplyAsync(original, original)).ok);
Require(!original.Keys.Intersect(new[] { "fDisableCam", "fEnableMultipleAudioDevices", "fDisableAudioCapture" }).Any());

for (int level = 0; level < 3; level++)
{
    var draft = new Dictionary<string, int?>(original);
    foreach (var (key, value) in Preset(level)) draft[key] = value;
    Require(Changes(original, draft).All(s => s.Name is "AVC444ModePreferred" or "MaxCompressionLevel" or "GraphicsProfile" or "ImageQuality"));
    Require(!NeedsRestart(original, draft) && Changes(draft, draft).Length == 0);
    Require(draft["ImageQuality"] == new[] { 4, 3, 1 }[level]);
}

for (int fps = 1; fps <= 60; fps++)
{
    int interval = FrameInterval(fps);
    int roundTrip = FrameRate(interval)!.Value;
    Require(FrameInterval(roundTrip) == interval && Math.Abs(fps - roundTrip) <= 1);
    var draft = new Dictionary<string, int?>(original) { [Frames] = interval };
    Require(NeedsRestart(original, draft) == (Changes(original, draft).Length == 1));
}
Require(FrameInterval(60) == 15 && FrameInterval(30) == 33 && FrameInterval(15) == 67);
foreach (int invalid in new[] { -1, 0, 61, int.MaxValue })
{
    try { FrameInterval(invalid); throw new InvalidOperationException(); }
    catch (ArgumentOutOfRangeException) { }
}
foreach (var (name, value) in new[] { ("MaxInstanceCount", 0), ("MaxMonitors", 17), ("ImageQuality", 0),
    ("MaxXResolution", 1920), ("KeepAliveEnable", 1), (Frames, 2) })
{
    var draft = new Dictionary<string, int?>(original) { [name] = value };
    Require(!(await ApplyAsync(original, draft)).ok);
}
Require(NeedsRestart(original, new Dictionary<string, int?>(original) { ["fEnableWddmDriver"] = 0 }));
Console.WriteLine("PASS policy presets, change isolation, FPS conversion, invalid input and restart prompts");

namespace SoulLink.Services
{
    internal static class LocalUserService
    {
        public static bool IsElevated() => throw new InvalidOperationException("Test must never reach the writer.");
    }
}
