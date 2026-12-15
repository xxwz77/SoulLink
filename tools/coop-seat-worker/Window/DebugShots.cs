using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

// One active encoder, no capture loop. A frame is annotated by the same navigation
// sample before the next Capture. Keep the last frame even when the encoder is busy.
internal sealed partial class DebugShots : IDisposable
{
    private const int MaxFrames = 300;
    private readonly List<SafeFileHandle> directories = new();
    private readonly Queue<string> files = new();
    private Task writer = Task.CompletedTask;
    private Mat? last;
    private long next;
    private string shieldSample = "";
    private bool force, disposed;
    private string route = "", node = "", phase = "world", name = "";
    public string? Folder { get; }
    public bool Failed { get; set; }
    public bool WriteFailed { get; private set; }

    public DebugShots()
    {
        if (DebugScreenshotPath.PreferredFor(Environment.UserName) is { } preferred)
            Folder = OpenFolder(preferred);
        WriteFailed = Folder == null;
    }

    private string? OpenFolder(string parent)
    {
        try
        {
            foreach (var part in DirectoryChain(parent))
            {
                directories.Add(PinDirectory(part));
            }
            var folder = Path.Combine(parent, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Environment.ProcessId}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(folder);
            directories.Add(PinDirectory(folder));
            return folder;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            CloseDirectories();
            return null;
        }
    }

    private static Stack<string> DirectoryChain(string path)
    {
        var chain = new Stack<string>();
        for (DirectoryInfo? part = new(path); part != null; part = part.Parent) chain.Push(part.FullName);
        return chain;
    }

    private static SafeFileHandle PinDirectory(string path)
    {
        // Open this component without following links and prevent it being moved while writing.
        const uint readAttributes = 0x80, openExisting = 3, openDirectoryWithoutFollowing = 0x02200000;
        var handle = CreateFileW(path, readAttributes, FileShare.Read | FileShare.Write, IntPtr.Zero,
            openExisting, openDirectoryWithoutFollowing, IntPtr.Zero);
        const int fileAttributeTagInfo = 9;
        if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, fileAttributeTagInfo, out var info, 8) ||
            (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
        {
            handle.Dispose();
            throw new IOException("无法核验调试截图目录。");
        }
        return handle;
    }

    private void CloseDirectories()
    {
        for (var i = directories.Count - 1; i >= 0; i--) directories[i].Dispose();
        directories.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag
    {
        public FileAttributes Attributes;
        public uint ReparseTag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out AttributeTag info, uint size);

    public void Stage(string code)
    {
        if (code.StartsWith("route-", StringComparison.Ordinal) && code.Length == 8 && char.IsAsciiDigit(code[6]) ||
            code == "route-file" || code.StartsWith("guest-route-", StringComparison.Ordinal)) { route = code; node = ""; }
        if (code.StartsWith("node-")) node = code;
        phase = code;
        force = true;
    }

    public void Observe(Mat frame)
    {
        try
        {
            if (last != null && Environment.TickCount64 >= next && writer.IsCompleted && !WriteFailed)
            {
                var pending = last;
                last = null;
                string file = name + shieldSample;
                shieldSample = "";
                writer = Task.Run(() => Write(pending, file, false));
                next = Environment.TickCount64 + 700;
            }
            last?.Dispose();
            last = frame.SubMat(new Rect(0, 0, frame.Width, frame.Height));
            name = $"{DateTime.Now:HHmmss-fff}_{route}_{node}_{phase}";
            if (force) { next = 0; force = false; }
        }
        catch (Exception) { WriteFailed = true; }
    }

    // Attach timing to the same retained evidence as the skill frame.
    internal void ShieldSample(string details)
    {
        // Preserve the sample across captures while the previous JPG is encoding.
        shieldSample = "_" + details;
        next = 0;
    }

    internal void MarkLoot(string mark)
    {
        name += "_" + mark;
        next = 0;
    }

    internal void MarkJump(string tier)
    {
        name += "_jump-" + tier;
        next = 0;
    }

    // Pair an actual key-release gap with the next available navigation
    // frame. Delays inside combat scripts and teleports are not movement gaps.
    internal void Resume(long milliseconds)
    {
        if (milliseconds < 150) return;
        name += $"_resume-{milliseconds}";
        next = 0;
    }

    public void Pose(WorldPoint point, double? heading, double distance, string keys) =>
        name += FormattableString.Invariant($"_x{point.X:F1}_y{point.Y:F1}_h{heading:F0}_d{distance:F1}_{keys}");

    public void Map(WorldPoint center, int slider, bool measured) =>
        name += FormattableString.Invariant($"_{(measured ? "fix" : "estimate")}{center.X:F0}-{center.Y:F0}_z{slider}");

    public void Pan(Point origin, int dx, int dy, bool retry)
    {
        name += $"_{(retry ? "retry" : "drag")}{origin.X}-{origin.Y}_by{dx}-{dy}";
        next = 0;
    }

    private void Write(Mat frame, string file, bool final)
    {
        using (frame)
        try
        {
            if (Folder is not { } folder) return;
            var path = Path.Combine(folder, file + (final ? Failed ? "_failed.png" : "_end.png" : ".jpg"));
            var bytes = final ? frame.ImEncode(".png") : frame.ImEncode(".jpg", [1, 94]);
            if (files.Count >= MaxFrames)
            {
                File.Delete(files.Peek());
                files.Dequeue();
            }
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            files.Enqueue(path);
            output.Write(bytes);
        }
        catch (Exception) { WriteFailed = true; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            writer.GetAwaiter().GetResult();
            if (last != null) Write(last, name + shieldSample, true);
            last = null;
            if (files.Count > 0 && Folder != null) MarkCompleted(Folder);
        }
        finally { CloseDirectories(); }
    }
}
