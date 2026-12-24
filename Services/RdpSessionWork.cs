using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

// A verified session worker needs output, not a visible viewport. Do not use
// RdpLiveDemand here: recording and viewers intentionally lift the mask as well.
internal static class RdpSessionWork
{
    internal readonly record struct Login(string AccountId, int SessionId, long LogonTime);
    private static readonly Lock Sync = new();
    private static readonly Dictionary<Login, int> Workers = new();
    private static readonly HashSet<Output> Pausing = new();

    internal static bool Active(Login login)
    {
        lock (Sync) return Workers.ContainsKey(login);
    }

    // Older clients ask for a single activity flag without a Windows
    // logon timestamp. That legacy signal can only veto a pause, never grant it.
    internal static bool Active(string accountId, int sessionId)
    {
        lock (Sync)
        {
            foreach (var login in Workers.Keys)
                if (login.AccountId == accountId && login.SessionId == sessionId) return true;
            return false;
        }
    }

    internal sealed class Lease : IDisposable
    {
        private readonly Login _login;
        private bool _released;
        internal Task Ready { get; }

        internal Lease(Login login)
        {
            _login = login;
            lock (Sync)
            {
                Workers[login] = Workers.GetValueOrDefault(login) + 1;
                List<Task>? pending = null;
                foreach (var output in Pausing)
                    if (output.Login == login) (pending ??= []).Add(output.Resumed);
                Ready = pending == null ? Task.CompletedTask : Task.WhenAll(pending);
            }
        }

        public void Dispose()
        {
            lock (Sync)
            {
                if (_released) return;
                _released = true;
                if (Workers[_login] == 1) Workers.Remove(_login);
                else Workers[_login]--;
            }
        }
    }

    // One instance per verified transport. Reserve before returning idle proof,
    // including the interval between choosing a command and reading its reply.
    // The socket owner never waits for the UI or the launching worker.
    internal sealed class Output(Login login) : IDisposable
    {
        internal Login Login { get; } = login;
        private TaskCompletionSource? _resumed;
        internal Task Resumed => _resumed!.Task;

        internal bool TryPause()
        {
            lock (Sync)
            {
                if (Workers.ContainsKey(Login)) return false;
                if (_resumed == null)
                {
                    _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    Pausing.Add(this);
                }
                return true;
            }
        }

        // Only a completed poll or retiring this exact connection clears the
        // reservation. ResumeWritten confirms the allow write, not a new frame.
        internal void Observe(DevNativeOutputState? state)
        {
            if (_resumed != null && state is DevNativeOutputState.Allowing or DevNativeOutputState.Unsupported
                or DevNativeOutputState.ResumeWritten or DevNativeOutputState.FreshRasterAfterResume)
                Clear();
        }

        private void Clear()
        {
            lock (Sync)
            {
                Pausing.Remove(this);
                _resumed?.TrySetResult();
                _resumed = null;
            }
        }

        public void Dispose() => Clear();
    }
}
