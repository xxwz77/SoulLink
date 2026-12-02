using System.IO;

namespace SoulLink.Plugins.TimeCalibration;

internal sealed class LegacyCalibrationLease(string path) : IDisposable
{
    private readonly Lock _gate = new();
    private FileStream? _lease;

    internal static string MarkerPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SoulLink", "windows-time-attempts.log");

    internal bool TryAcquire()
    {
        lock (_gate)
        {
            if (_lease != null) return true;
            try
            {
                try { _lease = OpenRead(); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    try
                    {
                        using var create = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    }
                    catch (IOException creationError) when ((creationError.HResult & 0xffff) is 80 or 183) { }
                    _lease = OpenRead();
                }
                return true;
            }
            catch (IOException ex) when (TimeCalibrationStore.IsSharingViolation(ex)) { return false; }
        }
    }

    private FileStream OpenRead()
        // Compatible releases share a read lease. The earlier scheduler requests exclusive read/write access.
        => new(path, FileMode.Open, FileAccess.Read, FileShare.Read);

    public void Dispose()
    {
        lock (_gate)
        {
            _lease?.Dispose();
            _lease = null;
        }
    }
}
