using System.Runtime.InteropServices;
using System.Text.Json;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

// An optional profile on a user-selected BGI file. A marker has to distinguish
// the active skill from the state after the specified command on that team.
internal sealed class TravelInterruptProfile(string key, Rect area, byte[] active, byte[] inactive)
{
    internal readonly string Key = key;
    internal readonly Rect Area = area;

    internal static TravelInterruptProfile? Read(JsonElement info)
    {
        if (!info.TryGetProperty("soullink_travel_interrupt", out var value)) return null;
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Any(p =>
            p.Name is not ("action" or "slot" or "x" or "y" or "width" or "height" or "active_gray" or "inactive_gray")))
            throw new InvalidDataException("赶路打断配置包含未知字段。");

        int Number(string key) => value.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.Number &&
            item.TryGetInt32(out int result) ? result : throw new InvalidDataException($"赶路打断配置缺少有效的 {key}。");
        string Text(string key) => value.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String &&
            item.GetString() is string text ? text : throw new InvalidDataException($"赶路打断配置缺少 {key}。");

        string action = Text("action");
        bool switching = action == "switch";
        int? slot = value.TryGetProperty("slot", out _) ? Number("slot") : null;
        if (switching ? slot is not (>= 1 and <= 4) : slot != null || action is not ("cancel_skill" or "jump"))
            throw new InvalidDataException("赶路打断动作或队伍槽位无效。");
        int x = Number("x"), y = Number("y"), width = Number("width"), height = Number("height");
        if (width is < 12 or > 80 || height is < 12 or > 80 || x < 1150 || y < 0 ||
            x > GameWindow.Width - width || y > GameWindow.Height - height)
            throw new InvalidDataException("赶路打断 HUD 区域超出范围。");

        byte[] Template(string key)
        {
            var pixels = new byte[width * height];
            string base64 = Text(key);
            if (base64.Length > 4 * ((pixels.Length + 2) / 3) ||
                !Convert.TryFromBase64String(base64, pixels, out int written) || written != pixels.Length ||
                pixels.Max() - pixels.Min() < 35)
                throw new InvalidDataException($"赶路打断像素参考 {key} 无效。");
            return pixels;
        }

        byte[] active = Template("active_gray"), inactive = Template("inactive_gray");
        if (Difference(active, inactive) < 24)
            throw new InvalidDataException("赶路打断的激活和解除参考过于相似。");
        return new TravelInterruptProfile(action == "cancel_skill" ? "E" : switching ? slot!.Value.ToString() : "SPACE",
            new Rect(x, y, width, height), active, inactive);
    }

    private static double Difference(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second)
    {
        int total = 0;
        for (int i = 0; i < first.Length; ++i) total += Math.Abs(first[i] - second[i]);
        return (double)total / first.Length;
    }

    // null means an obscured, shifted or ambiguous HUD. Neither action nor
    // confirmation may use the absence of the active template alone.
    internal bool? Observe(ReadOnlySpan<byte> pixels)
    {
        if (pixels.Length != active.Length) return null;
        double a = Difference(pixels, active), b = Difference(pixels, inactive);
        return a <= 12 && a + 10 < b ? true : b <= 12 && b + 10 < a ? false : null;
    }
}

internal sealed partial class SeatNavigation
{
    private sealed class TravelInterruptSession(TravelInterruptProfile profile)
    {
        internal readonly TravelInterruptProfile Profile = profile;
        internal long NextObservation;
        private bool sent;
        private int activeFrames, inactiveFrames;

        internal bool ConfirmedInactive => inactiveFrames >= 2;
        internal bool MayTry => !sent;

        internal bool Observe(bool? active)
        {
            activeFrames = active == true ? Math.Min(activeFrames + 1, 2) : 0;
            inactiveFrames = active == false ? Math.Min(inactiveFrames + 1, 2) : 0;
            if (ConfirmedInactive) sent = false;
            return activeFrames >= 2 && !sent;
        }

        internal void MarkSent()
        {
            sent = true;
            activeFrames = inactiveFrames = 0;
        }
    }

    private bool? ReadTravelMarker(TravelInterruptProfile profile)
    {
        using var frame = GameVision.CaptureIfAvailable(_game, fresh: true);
        if (frame is null || frame.Width != GameWindow.Width || frame.Height != GameWindow.Height ||
            _vision.Motion(frame) != SeatMotion.Normal) return null;
        using var crop = new Mat(frame, profile.Area);
        using var gray = new Mat();
        Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
        byte[] bytes = new byte[gray.Width * gray.Height];
        Marshal.Copy(gray.Data, bytes, 0, bytes.Length);
        return profile.Observe(bytes);
    }

    private async Task<bool> InterruptTravelAsync(TravelInterruptSession session, SeatMovement movement, long now)
    {
        if (now < session.NextObservation) return false;
        session.NextObservation = now + 150;
        var active = ReadTravelMarker(session.Profile);
        movement.CheckDeadline();
        session.Observe(active);
        if (active != true || !session.MayTry) return false;

        movement.Stop();
        await Task.Delay(70, _ct);
        // Recheck once after releasing movement. A ride which has already
        // ended must not receive the key that can start it again.
        if (!session.Observe(ReadTravelMarker(session.Profile)))
        {
            session.Observe(null);
            return true;
        }
        _ct.ThrowIfCancellationRequested();
        session.MarkSent();
        _game.Press(session.Profile.Key);
        Diagnostic?.Invoke("travel-skill-interrupt");
        for (int sample = 0; sample < 5 && !session.ConfirmedInactive; sample++)
        {
            await Task.Delay(110, _ct);
            session.Observe(ReadTravelMarker(session.Profile));
        }
        Diagnostic?.Invoke(session.ConfirmedInactive ? "travel-skill-cleared" : "travel-skill-unconfirmed");
        return true;
    }
}
