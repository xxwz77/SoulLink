namespace SoulLink.Plugins.Gathering;

internal sealed class GatheringRuns
{
    private sealed class Active(string profile, CancellationToken accountLife, CancellationTokenSource source)
    {
        internal string Profile { get; } = profile;
        internal CancellationToken AccountLife { get; } = accountLife;
        internal CancellationTokenSource Source { get; } = source;
        internal Task Task { get; set; } = Task.CompletedTask;
    }

    private readonly object gate = new();
    private readonly Dictionary<string, Active> sessions = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? lifetime;
    private Task stopping = Task.CompletedTask;
    private bool suspended = true;

    internal void Start()
    {
        lock (gate)
        {
            if (!stopping.IsCompleted) throw new InvalidOperationException("采集模块仍在退出。");
            lifetime ??= new CancellationTokenSource();
            suspended = false;
        }
    }

    internal bool TrySuspendForUpdate()
    {
        lock (gate)
        {
            if (sessions.Count > 0) return false;
            suspended = true;
            return true;
        }
    }

    internal Task StopAsync()
    {
        lock (gate)
        {
            if (lifetime is not { } source) return stopping;
            suspended = true;
            lifetime = null;
            return stopping = StopAsync(source, sessions.Values.Select(entry => entry.Task).ToArray());
        }
    }

    private static async Task StopAsync(CancellationTokenSource source, Task[] pending)
    {
        using (source)
        {
            try { await source.CancelAsync().ConfigureAwait(false); }
            finally
            {
                try { await Task.WhenAll(pending).ConfigureAwait(false); }
                catch (OperationCanceledException) when (source.IsCancellationRequested) { }
            }
        }
    }

    internal (bool Busy, bool CanStop) State(string session, string profile, CancellationToken accountLife)
    {
        lock (gate)
            return sessions.TryGetValue(session, out var active) ? (true, Owns(active, profile, accountLife)) : (false, false);
    }

    internal Task RunAsync(string session, string profile, CancellationToken accountLife, Func<CancellationToken, Task> body)
    {
        lock (gate)
        {
            if (suspended || lifetime == null) throw new InvalidOperationException("采集模块暂不可用。");
            if (sessions.ContainsKey(session)) throw new InvalidOperationException("所选 Windows 会话已有采集任务。");
            accountLife.ThrowIfCancellationRequested();
            var active = new Active(profile, accountLife, CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, accountLife));
            sessions.Add(session, active);
            return active.Task = Task.Run(() => ExecuteAsync(session, active, body));
        }
    }

    internal async Task CancelAsync(string session, string profile, CancellationToken accountLife)
    {
        CancellationTokenSource? source;
        lock (gate)
            source = sessions.TryGetValue(session, out var active) && Owns(active, profile, accountLife) ? active.Source : null;
        try { if (source != null) await source.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
    }

    private static bool Owns(Active active, string profile, CancellationToken accountLife) =>
        !accountLife.IsCancellationRequested && active.Profile == profile && active.AccountLife == accountLife;

    private async Task ExecuteAsync(string session, Active active, Func<CancellationToken, Task> body)
    {
        try
        {
            active.Source.Token.ThrowIfCancellationRequested();
            await body(active.Source.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (gate) sessions.Remove(session);
            active.Source.Dispose();
        }
    }
}
