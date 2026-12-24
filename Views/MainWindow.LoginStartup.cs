using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class MainWindow
{
    private async Task PrepareLoginAsync(LoginStartup login)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(RdpSessionOperation.DesktopExitToken);
        bool interrupted = false;
        void Interact(object sender, InputEventArgs e) => interrupted = true;
        void CloseStartup(object? sender, EventArgs e) => lifetime.Cancel();
        PreviewKeyDown += Interact;
        PreviewMouseDown += Interact;
        Closed += CloseStartup;
        try
        {
            bool ready = await login.PrepareAsync(InstallAsync, DesktopPlugins.UpdateSelectedAtStartupAsync,
                (stage, error) => ApplicationLog.Write("app",
                    $"startup_update stage={stage} result={(stage == "desktop-retry" ? "retry" : "skipped")} error={error.GetType().Name}"), lifetime.Token);
            if (ready && !lifetime.IsCancellationRequested && !Dispatcher.HasShutdownStarted)
                ConsoleView.QueueNativeStartupFromMainWindow();
        }
        finally
        {
            PreviewKeyDown -= Interact;
            PreviewMouseDown -= Interact;
            Closed -= CloseStartup;
        }

        string? BlockReason() =>
            interrupted ? "user_interaction" :
            lifetime.IsCancellationRequested ? "exiting" :
            !App.Config.Settings.CheckUpdatesBeforeAutoConnect ? "disabled" :
            _updateWindow != null ? "manual_update" :
            ConsoleView.HasOpenOrConnectingRdp ? "rdp_active" : null;

        static bool Skip(string reason)
        {
            ApplicationLog.Write("app", $"startup_update stage=desktop result=skipped reason={reason}");
            return false;
        }

        async Task<bool> InstallAsync(IProgress<double> progress, CancellationToken token)
        {
            if (CloudUpdater.IsDevelopmentBuild) return Skip("dev");
            if (BlockReason() is { } blocked) return Skip(blocked);
            var endpoint = CloudUpdater.ConfiguredUpdateEndpoint;
            var experimental = CloudUpdater.IncludesExperimentalUpdates;
            ApplicationLog.Write("app", $"startup_update stage=manifest result=checking configured={endpoint != null} experimental={experimental}");
            var release = await CloudUpdater.FetchLoginReleaseAsync(endpoint, experimental, token);
            token.ThrowIfCancellationRequested();
            bool NeedsRecheck() => LoginStartup.RecheckCandidate(endpoint == CloudUpdater.ConfiguredUpdateEndpoint,
                experimental == CloudUpdater.IncludesExperimentalUpdates,
                release is { IsExperimental: false } && CloudUpdater.IsNewer(release));

            if (NeedsRecheck()) throw new LoginStartup.CandidateChangedException();
            ShowCheckedRelease(release);
            if (BlockReason() is { } reason) return Skip(reason);
            if (release == null) return Skip("no_release");
            if (!CloudUpdater.CanInstall(release)) return Skip("no_eligible_upgrade");
            string? package = null;
            try
            {
                ApplicationLog.Write("app", $"startup_update stage=download result=starting version={release.Version}");
                try { package = await CloudUpdater.DownloadAsync(release, progress, token); }
                catch (InvalidOperationException) when (NeedsRecheck())
                {
                    throw new LoginStartup.CandidateChangedException();
                }
                token.ThrowIfCancellationRequested();
                if (BlockReason() is { } changed) return Skip(changed);
                if (NeedsRecheck()) throw new LoginStartup.CandidateChangedException();
                if (Application.Current is not App app) return Skip("exiting");
                if (CloudUpdater.StartInstaller(package, release, loginUpdate: true) is { } failure)
                {
                    // StartInstaller returns fixed, user-facing reasons, never paths or endpoint details.
                    ApplicationLog.Write("app", $"startup_update stage=installer result=skipped reason={failure}");
                    return false;
                }
                package = null;
                ApplicationLog.Write("app", $"startup_update stage=installer result=started version={release.Version}");
                app.ExitApp();
                return true;
            }
            finally { CloudUpdater.RemoveDownloadedPackage(package); }
        }
    }
}
