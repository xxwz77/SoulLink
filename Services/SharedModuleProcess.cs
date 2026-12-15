using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

// One owner per verified module activation. Only the host can write to the inherited
// control pipe. Each grant refers to a session worker already identified by the host.
internal sealed class SharedModuleProcess(string directory, string moduleId)
{
    private const string Entry = "SoulLink.Coordinator";
    private readonly SemaphoreSlim gate = new(1, 1);
    private Process? current;
    private int users;

    internal static bool HasEntry(ZipArchive package)
    {
        foreach (var suffix in new[] { ".exe", ".dll", ".runtimeconfig.json", ".deps.json" })
            if (package.GetEntry("worker/" + Entry + suffix) == null) return false;
        return true;
    }

    private Process Start()
    {
        var process = Process.Start(new ProcessStartInfo(Path.Combine(directory, Entry + ".exe"), "--module-coordinator")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true
        }) ?? throw new InvalidOperationException("无法启动模块共享进程。");
        ApplicationLog.Write("app", $"module={moduleId} coordinator=started pid={process.Id}");
        return process;
    }

    internal async Task RunAsync(int pid, int session, string sid,
        Func<int, string, Task> communicate, CancellationToken token)
    {
        string endpoint = "SoulLinkShared-" + Guid.NewGuid().ToString("N");
        Process owner;
        int coordinatorPid;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (current is { HasExited: true })
            {
                current.Dispose();
                current = null;
                users = 0;
            }
            owner = current ??= Start();
            coordinatorPid = owner.Id;
            users++;
            // Serialize admission only. Neither task traffic nor callbacks hold the gate.
            try
            {
                await owner.StandardInput.WriteLineAsync($"{endpoint} {pid} {session} {sid}").ConfigureAwait(false);
                await owner.StandardInput.FlushAsync().ConfigureAwait(false);
            }
            catch
            {
                await ReleaseAsync(owner).ConfigureAwait(false);
                throw;
            }
        }
        finally { gate.Release(); }

        try
        {
            token.ThrowIfCancellationRequested();
            await communicate(coordinatorPid, endpoint).ConfigureAwait(false);
        }
        finally
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try { await ReleaseAsync(owner).ConfigureAwait(false); }
            finally { gate.Release(); }
        }
    }

    private async Task ReleaseAsync(Process owner)
    {
        if (current != owner || --users != 0) return;
        try
        {
            current = null;
            try { owner.StandardInput.Close(); }
            catch (IOException) { }
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await owner.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                ApplicationLog.Write("app", $"module={moduleId} coordinator=exit-timeout pid={owner.Id}");
                return;
            }
            ApplicationLog.Write("app", $"module={moduleId} coordinator=exited pid={owner.Id} code={owner.ExitCode}");
        }
        finally { owner.Dispose(); }
    }
}
