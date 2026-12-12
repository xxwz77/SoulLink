using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace SoulLink.Services;

public static class PointerAcceleration
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseParameters
    {
        public int Threshold1, Threshold2, Acceleration;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(int action, int parameter, ref MouseParameters settings, int flags);

    private const int GetMouse = 0x0003;
    private const int SetMouse = 0x0004;
    private const int NotifyChange = 0x02;
    private static MouseParameters _original;
    private static readonly Ownership Setting = new(Disable, Restore);

    public static bool IsDisabled => Setting.IsDisabled;
    public static int PushDisabled() => Setting.PushDisabled();
    public static void PopRestore(int token) => Setting.PopRestore(token);
    public static void ForceRestore() => Setting.ForceRestore();

    private static bool Disable()
    {
        var original = new MouseParameters();
        var disabled = new MouseParameters();
        if (!SystemParametersInfo(GetMouse, 0, ref original, 0) ||
            original is { Acceleration: 0, Threshold1: 0, Threshold2: 0 } ||
            !SystemParametersInfo(SetMouse, 0, ref disabled, NotifyChange)) return false;
        _original = original;
        return true;
    }

    private static bool Restore()
    {
        var current = new MouseParameters();
        if (!SystemParametersInfo(GetMouse, 0, ref current, 0)) return false;
        // A later change to the system settings invalidates this instance's snapshot.
        if (current.Acceleration != 0 || current.Threshold1 != 0 || current.Threshold2 != 0) return true;
        // The original temporary change never overwrote the saved user preference.
        return SystemParametersInfo(SetMouse, 0, ref _original, NotifyChange);
    }

    internal sealed class Ownership(Func<bool> disable, Func<bool> restore)
    {
        private readonly Lock _gate = new();
        private int _ownerCount;
        private int _generation;
        private bool _restorePending;

        internal bool IsDisabled
        {
            get { lock (_gate) return _ownerCount > 0; }
        }

        internal int PushDisabled()
        {
            lock (_gate)
            {
                if (_ownerCount == 0)
                {
                    if (_restorePending && !TryRestore()) return -1;
                    try { if (!disable()) return -1; }
                    catch (Exception) { return -1; }
                    _restorePending = true;
                }
                _ownerCount++;
                return _generation;
            }
        }

        internal void PopRestore(int token)
        {
            lock (_gate)
            {
                if (token < 0 || token != _generation || _ownerCount == 0) return;
                if (--_ownerCount == 0)
                {
                    _generation++;
                    TryRestore();
                }
            }
        }

        internal void ForceRestore()
        {
            lock (_gate)
            {
                if (!_restorePending) return;
                _ownerCount = 0;
                _generation++;
                TryRestore();
            }
        }

        private bool TryRestore()
        {
            try { if (restore()) _restorePending = false; }
            catch (Exception) { }
            return !_restorePending;
        }
    }
}
