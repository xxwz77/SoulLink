using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink;
using SoulLink.Services;
using SoulLink.Updater;

internal static class LoginStartupCheck
{
    internal static async Task RunAsync(string root)
    {
        static void Require(bool result)
        {
            if (!result) throw new InvalidOperationException("Login startup regression.");
        }
        Require(LoginStartup.Create([], true, 15) == null &&
            LoginStartup.Create(["--autostart"], false, 15) == null &&
            LoginStartup.Create(["--page=autostart"], true, 15) == null);
        var queue = new StartupRdpQueue(1);
        var watch = Stopwatch.StartNew();
        await Task.WhenAll(queue.WaitForTurnAsync(default), queue.WaitForTurnAsync(default));
        Require(watch.ElapsedMilliseconds >= 950);
        using var cancelled = new CancellationTokenSource();
        var waiting = queue.WaitForTurnAsync(cancelled.Token);
        cancelled.Cancel();
        try { await waiting; throw new Exception("Cancelled connection submitted."); }
        catch (OperationCanceledException) { }
        var immediate = new StartupRdpQueue(0);
        Require(immediate.WaitForTurnAsync(default).IsCompletedSuccessfully &&
            immediate.WaitForTurnAsync(default).IsCompletedSuccessfully);
        Console.WriteLine("PASS shared RDP spacing without login update preparation, zero interval and cancellation");
        var login = LoginStartup.Create(["--AUTOSTART"], true, 3)!;
        int desktop = 0, modules = 0, skipped = 0;
        Task<bool> Install(IProgress<double> progress, CancellationToken token)
        {
            ++desktop;
            progress.Report(.5);
            return Task.FromResult(true);
        }
        Task Updates(CancellationToken token) { ++modules; return Task.CompletedTask; }
        void Log(string stage, Exception ex) => ++skipped;
        Require(!await login.PrepareAsync(Install, Updates, Log, default) && login.Waiting && desktop == 1 && modules == 0);

        var installer = new ProcessStartInfo();
        UpdateRestartContext.Set(installer, root, Path.Combine(root, "config.json"), ["--identity=SoulLink", LoginStartup.Resume]);
        var prior = Environment.GetEnvironmentVariable("SOULLINK_UPDATE_RESTART_ARGS_V1");
        try
        {
            Environment.SetEnvironmentVariable("SOULLINK_UPDATE_RESTART_ARGS_V1", installer.Environment["SOULLINK_UPDATE_RESTART_ARGS_V1"]);
            var info = UpdateRestartContext.CreateMainStartInfo("SoulLink.exe", root);
            var resume = LoginStartup.Create(info.ArgumentList.ToArray(), true, 3)!;
            Require(resume.Resumed && !info.Environment.ContainsKey("SOULLINK_UPDATE_RESTART_ARGS_V1"));
            Require(await resume.PrepareAsync(Install, Updates, Log, default) && desktop == 1 && modules == 1 && !resume.Waiting);
        }
        finally { Environment.SetEnvironmentVariable("SOULLINK_UPDATE_RESTART_ARGS_V1", prior); }

        var offline = LoginStartup.Create(["--autostart"], true, 3)!;
        var never = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Require(await offline.PrepareAsync((_, _) => never.Task, _ => throw new IOException(), Log, default)
            .WaitAsync(TimeSpan.FromSeconds(6)));
        Require(!offline.Waiting && skipped == 2);
        never.SetResult(true);
        var exit = LoginStartup.Create(["--autostart"], true, 15)!;
        Require(!await exit.PrepareAsync(Install, Updates, Log, new CancellationToken(true)) && desktop == 1);
        Console.WriteLine("PASS opt-in, one restart, module order, timeout, offline fallback and cancellation");

        string app = Directory.CreateDirectory(Path.Combine(root, "installed")).FullName;
        string exe = Path.Combine(app, "SoulLink.exe"), helper = Path.Combine(app, "component.dll");
        File.WriteAllText(exe, "original");
        File.WriteAllText(helper, "before");
        string package = Path.Combine(root, "update.zip");
        using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
        {
            using (var file = new StreamWriter(zip.CreateEntry("SoulLink.exe").Open())) file.Write("replaced");
            using (var file = new StreamWriter(zip.CreateEntry("component.dll").Open())) file.Write("after");
        }
        var change = new UpdateTransaction(app, "SoulLink.exe");
        Require(!change.CanRestartOriginal);
        // The entry point is replaced last. Lock it to exercise rollback of a changed companion file.
        using (File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { change.Apply(package, false); throw new InvalidOperationException("Locked update succeeded."); }
            catch (IOException) { }
        }
        Require(change.CanRestartOriginal && File.ReadAllText(exe) == "original" && File.ReadAllText(helper) == "before");
        change.Apply(package, false);
        Require(!change.CanRestartOriginal && File.ReadAllText(exe) == "replaced" && File.ReadAllText(helper) == "after");
        Console.WriteLine("PASS locked entry rollback and successful offline transaction");
    }
}
