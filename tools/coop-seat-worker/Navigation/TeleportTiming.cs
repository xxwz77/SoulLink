using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.CoopSeat;

// Behavioural reference: AYAPNZ/bettergi-plugins, GeminiTeleport 356aeaeb.
// Only plain configuration values are read. No plugin code or input driver is loaded.
internal sealed record TeleportSettings(
    double OperationDelayScale = 1,
    double RecognitionDelayScale = 1,
    bool UseFastOpenMap = false,
    bool EnableWheelZoom = true,
    double WheelZoomMaxDelta = 1.1,
    double MinZoomLevel = 1,
    double MaxZoomLevel = 6,
    double CostSwitchAreaMs = 595,
    double CostZoomSliderBaseMs = 280,
    double CostZoomWheelBaseMs = 80,
    double CostDragFixedMs = 215,
    double CostDragMsPer100Px = 10,
    double CostLocalLocateMs = 55,
    double CostSecondarySelectMs = 595)
{
    internal static readonly TeleportSettings Defaults = new();

    internal static TeleportSettings Load(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return Defaults;
        try
        {
            var path = Path.Combine(root, "User", "PluginData", "gemini_teleport", "settings.json");
            if (!File.Exists(path)) return Defaults;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is <= 0 or > 65_536) return Defaults;
            var data = new byte[(int)stream.Length];
            stream.ReadExactly(data);
            return Parse(data.AsSpan().StartsWith("\uFEFF"u8) ? data.AsMemory(3) : data);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            // An absent, truncated or incompatible optional profile is never a route failure.
            return Defaults;
        }
    }

    internal static TeleportSettings Parse(ReadOnlyMemory<byte> bytes)
    {
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions
            { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 8 });
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return Defaults;
        var entries = new Dictionary<string,JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in doc.RootElement.EnumerateObject()) entries[kv.Name] = kv.Value;
        bool Flag(string key, bool fallback) => entries.GetValueOrDefault(key).ValueKind switch
        {
            JsonValueKind.True => true, JsonValueKind.False => false, _ => fallback
        };
        double Number(string key, double fallback)
        {
            var field = entries.GetValueOrDefault(key);
            return field.ValueKind == JsonValueKind.Number && field.TryGetDouble(out var v) && double.IsFinite(v) ? v : fallback;
        }
        bool migrate = Number("CostModelVersion", 0) < 7;
        double Cost(string name, double fallback, double min, double max, params ReadOnlySpan<double> retired)
        {
            double t = Number(name, fallback);
            if (name == nameof(CostSecondarySelectMs) && t <= 0) return fallback;
            if (migrate)
                foreach (var preset in retired)
                    if (Math.Abs(preset - t) < .001) return fallback;
            return Math.Clamp(t, min, max);
        }
        static double Snap(double n) => Math.Round(5 * Math.Clamp(n, .2, 3), MidpointRounding.AwayFromZero) / 5;
        var lower = Math.Clamp(Number(nameof(MinZoomLevel), 1), 1, 6);
        var sense = Snap(Number(nameof(RecognitionDelayScale), 1));
        if (sense == 1 && Number("DelaySettingsVersion", 0) < 1)
            sense = Snap(1 + Math.Clamp(Number("MapZoomDistanceForce", 0), 0, 5) / 5);
        return new(
            Snap(Number(nameof(OperationDelayScale), 1)), sense,
            Flag(nameof(UseFastOpenMap), false), Flag(nameof(EnableWheelZoom), true),
            Math.Clamp(Number(nameof(WheelZoomMaxDelta), 1.1), .1, 2.5), lower,
            Math.Clamp(Number(nameof(MaxZoomLevel), 6), lower, 6),
            Cost(nameof(CostSwitchAreaMs), 595, 50, 5000, 615, 580, 560),
            Cost(nameof(CostZoomSliderBaseMs), 280, 30, 3000, 260, 240, 135),
            Cost(nameof(CostZoomWheelBaseMs), 80, 20, 2000, 100, 108),
            Cost(nameof(CostDragFixedMs), 215, 20, 3000, 190, 315),
            Cost(nameof(CostDragMsPer100Px), 10, 1, 500, 14, 12),
            Cost(nameof(CostLocalLocateMs), 55, 5, 1000, 60),
            Cost(nameof(CostSecondarySelectMs), 595, 50, 3000, 330, 230, 260));
    }
}

// A worker may run more than one route. Calibration and timers belong to the
// current operation, never a process-wide mutable "last account".
internal static class TeleportTiming
{
    private static readonly AsyncLocal<Scope?> Active = new();
    private static TeleportSettings Current => Active.Value?.Settings ?? TeleportSettings.Defaults;

    private sealed class Scope(TeleportSettings settings, Scope? prior) : IDisposable
    {
        internal TeleportSettings Settings => settings;
        internal readonly ShortTimer? Clock = OperatingSystem.IsWindows() ? new ShortTimer() : null;
        public void Dispose()
        {
            Active.Value = prior;
            Clock?.Dispose();
        }
    }

    internal static IDisposable Enter(TeleportSettings settings)
    {
        var scope = new Scope(settings, Active.Value);
        Active.Value = scope;
        return scope;
    }

    internal static double OperationDelayScale => Current.OperationDelayScale;
    internal static double RecognitionDelayScale => Current.RecognitionDelayScale;
    internal static bool FastOpenMap => Current.UseFastOpenMap;
    internal static bool EnableWheelZoom => Current.EnableWheelZoom;
    internal static double WheelZoomMaxDelta => Current.WheelZoomMaxDelta;
    internal static double MinZoomLevel => Current.MinZoomLevel;
    internal static double MaxZoomLevel => Current.MaxZoomLevel;
    internal static double CostSwitchAreaMs => Current.CostSwitchAreaMs;
    internal static double CostZoomSliderBaseMs => Current.CostZoomSliderBaseMs;
    internal static double CostZoomWheelBaseMs => Current.CostZoomWheelBaseMs;
    internal static double CostDragFixedMs => Current.CostDragFixedMs;
    internal static double CostDragMsPer100Px => Current.CostDragMsPer100Px;
    internal static double CostLocalLocateMs => Current.CostLocalLocateMs;
    internal static double CostSecondarySelectMs => Current.CostSecondarySelectMs;
    internal static int Interpolate(double factor, int fast, int normal, int slow, int minValue = 0)
    {
        double multiplier = double.IsFinite(factor) ? Math.Clamp(factor, .2, 3) : 1;
        double ms = multiplier < 1 ? fast + (normal - fast) * ((multiplier - .2) / .8)
                                   : normal + (slow - normal) * (multiplier - 1);
        return Math.Max(minValue, (int)Math.Round(ms, MidpointRounding.AwayFromZero));
    }

    private static int Input(int lo, int normal, int hi) => Interpolate(OperationDelayScale, lo, normal, hi);
    private static int Vision(int lo, int normal, int hi) => Interpolate(RecognitionDelayScale, lo, normal, hi);

    // Input samples in milliseconds, at 0.2x, 1x and 2x.
    internal static int ClickPreDownMs => Input(5, 6, 10);
    internal static int ClickHoldMs => Input(15, 20, 28);
    internal static int OperationStepDelayMs => Input(18, 25, 38);
    internal static int DragPreHoldMs => OperationStepDelayMs;
    internal static int DragStep0HoldMs => Input(25, 35, 48);
    internal static int DragStepIntervalMs => Input(1, 5, 16);
    internal static int DragMinBrakeHoldMs => Input(75, 100, 135);
    internal static int WheelPreScrollDelayMs => Input(5, 10, 18);
    internal static int WheelNotchIntervalMs => Input(2, 10, 20);
    internal static int SliderPostMoveSettleMs => Input(10, 15, 25);
    internal static int OptionListClickPreDownMs => Input(25, 35, 50);
    internal static int OptionListReclickPreDownMs => Input(12, 15, 22);

    internal static int SwallowProbeMs => Vision(220, 280, 360);
    internal static int BigMapInputReadyDelayMs => Vision(50, 65, 90);
    internal static int BigMapRenderToleranceBaseMs => Vision(1500, 1600, 2200);
    internal static int UndergroundToGroundDelayMs => Vision(75, 95, 130);
    internal static int UndergroundToGroundPollTimeoutMs => Vision(250, 320, 450);

    internal static int AreaDrawerOpenInitialDelayMs => Vision(100, 110, 140);
    internal static int AreaDrawerPollTimeoutMs => Vision(1000, 1100, 1500);
    internal static int AreaDrawerOcrFallbackDelayMs => Vision(220, 240, 320);
    internal static int AreaDrawerCloseInitialDelayMs => Vision(85, 95, 125);
    internal static int AreaDrawerCloseTimeoutMs => Vision(450, 500, 700);
    internal static int TeyvatDirectClickOrZoomReadyAfterClickMs => Vision(160, 190, 250);
    internal static int TeyvatDragReadyAfterClickMs => Vision(510, 535, 595);
    internal static int TeyvatPostDrawerCloseSettleMs => Vision(25, 30, 45);

    internal static int WheelSettleMs => Vision(55, 75, 130);
    internal static int SliderZoomMotionWaitMs => Vision(160, 200, 280);
    internal static int SliderZoomMinSettleShortMs => Vision(35, 45, 70);
    internal static int SliderZoomMinSettleLongMs => Vision(70, 85, 120);
    internal static int SliderZoomStableTimeoutShortMs => Vision(180, 210, 300);
    internal static int SliderZoomStableTimeoutLongMs => Vision(260, 300, 420);
    internal static int DragMotionWaitMs => Vision(130, 150, 220);
    internal static int DragStableTimeoutShortMs => Vision(250, 280, 400);
    internal static int DragStableTimeoutLongMs => Vision(320, 350, 500);
    internal static int DragMinSettleShortMs => Vision(25, 30, 45);
    internal static int DragMinSettleLongMs => Vision(65, 75, 110);
    internal static int DragMinSettleHighZoomMs => Vision(95, 110, 150);

    internal static int BasePopupTimeoutMs => Vision(500, 600, 850);
    internal static int ExtendedPopupTimeoutMs => Vision(1150, 1300, 1750);
    internal static int OptionListPopupDelayMs => Vision(250, 270, 350);
    internal static int OptionListRetryDelayMs => Vision(60, 70, 100);
    internal static int OptionListAppearTimeoutMs => Vision(1000, 1150, 1550);
    internal static int OptionListReclickGapMs => Vision(240, 270, 360);
    internal static int NonTpDetectDelayMs => Vision(180, 200, 260);
    internal static int WhitePanelDismissDelayMs => Vision(210, 250, 330);
    internal static int LoadingConfirmTimeoutMs => Vision(4500, 5000, 6500);
    internal static int UiConfirmRepressTimeoutMs => Vision(1800, 2000, 2600);
    internal static int FadeFirstDelayMs => Vision(200, 220, 280);
    internal static int ConfirmPollMs => Vision(15, 20, 30);
    internal static int FadeFirstPollMs => Vision(45, 60, 90);
    internal static int RepressGapMs => Vision(250, 280, 360);

    internal static Task Delay(int ms, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ms <= 0) return Task.CompletedTask;
        if (ms <= 40 && Active.Value?.Clock?.Wait(ms, ct) == true) return Task.CompletedTask;
        return Task.Delay(ms, ct);
    }

    // Short input intervals must not round up to a system tick. Use a private
    // one-shot timer instead of spinning or changing the system timer resolution.
    private sealed class ShortTimer : WaitHandle
    {
        [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", ExactSpelling = true)]
        private static extern SafeWaitHandle CreateTimer(nint attributes, nint name, uint flags, uint access);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern bool SetWaitableTimer(SafeWaitHandle timer, in long dueTime, int period,
            nint routine, nint argument, bool resume);
        private int _busy;

        public ShortTimer() => SafeWaitHandle = CreateTimer(0, 0, 2, 0x00100002);

        internal bool Wait(int ms, CancellationToken token)
        {
            if (SafeWaitHandle.IsInvalid || Interlocked.Exchange(ref _busy, 1) != 0) return false;
            try
            {
                long due = -10_000L * ms;
                if (!SetWaitableTimer(SafeWaitHandle, in due, 0, 0, 0, false)) return false;
                WaitOne(ms + 20);
                token.ThrowIfCancellationRequested();
                return true;
            }
            finally { Volatile.Write(ref _busy, 0); }
        }
    }
}
