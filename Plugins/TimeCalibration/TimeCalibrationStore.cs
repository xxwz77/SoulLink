using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SoulLink.Plugins.TimeCalibration;

internal sealed class TimeCalibrationStore(string directory)
{
    private readonly DirectoryInfo _directory = new(directory);
    private readonly Lock _directoryGate = new();
    private bool _directoryReady;

    internal TimeCalibrationStore() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SoulLink-TimeCalibration")) { }

    internal TimeCalibrationState Update(Func<TimeCalibrationState, TimeCalibrationState> change, CancellationToken token)
    {
        EnsureDirectory();
        using var access = AcquireStateLock(token);
        token.ThrowIfCancellationRequested();
        var current = ReadState();
        var next = change(current);
        if (next == current) return current;
        token.ThrowIfCancellationRequested();
        next = next with { Revision = current.Revision + 1 };
        WriteState(next);
        return next;
    }

    internal FileStream? TryAcquireOperation()
    {
        EnsureDirectory();
        return TryAcquire(Path.Combine(_directory.FullName, "operation.lock"));
    }

    private FileStream AcquireStateLock(CancellationToken token)
    {
        string path = Path.Combine(_directory.FullName, "state.lock");
        long start = Environment.TickCount64;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (TryAcquire(path) is { } access) return access;
            if (Environment.TickCount64 - start >= 3000)
                throw new IOException("另一处正在使用时间校准设置，请稍后再试。");
            token.WaitHandle.WaitOne(25);
        }
    }

    private static FileStream? TryAcquire(string path)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when (IsSharingViolation(ex)) { return null; }
    }

    internal static bool IsSharingViolation(IOException ex) => (ex.HResult & 0xffff) is 32 or 33;

    private void EnsureDirectory()
    {
        lock (_directoryGate)
        {
            if (_directoryReady) return;
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            if (!_directory.Exists)
            {
                var security = new DirectorySecurity();
                security.SetOwner(admins);
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                foreach (var identity in new[] { admins, system })
                    security.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                        AccessControlType.Allow));
                _directory.Create(security);
            }

            _directory.Refresh();
            if ((_directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("时间校准设置目录不能使用重解析点。");
            var actual = _directory.GetAccessControl();
            var owner = (SecurityIdentifier?)actual.GetOwner(typeof(SecurityIdentifier));
            if (owner == null || (!admins.Equals(owner) && !system.Equals(owner)) || !actual.AreAccessRulesProtected ||
                actual.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                    .OfType<FileSystemAccessRule>().Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                        !admins.Equals(rule.IdentityReference) && !system.Equals(rule.IdentityReference)))
                throw new UnauthorizedAccessException("时间校准设置目录的访问权限无效。");
            _directoryReady = true;
        }
    }

    private string StatePath => Path.Combine(_directory.FullName, "settings.json");

    private TimeCalibrationState ReadState()
    {
        try
        {
            using var stream = File.OpenRead(StatePath);
            var state = JsonSerializer.Deserialize(stream, TimeCalibrationJson.Default.TimeCalibrationState);
            return state?.Settings is { IsValid: true } ? state : throw new InvalidDataException("时间校准设置无效。");
        }
        catch (FileNotFoundException) { return TimeCalibrationState.Default; }
    }

    private void WriteState(TimeCalibrationState state)
    {
        string path = StatePath;
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, state, TimeCalibrationJson.Default.TimeCalibrationState);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}

[JsonSerializable(typeof(TimeCalibrationState))]
[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
internal partial class TimeCalibrationJson : JsonSerializerContext;
