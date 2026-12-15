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
                    $"startup_update stage={stage} result=skipped error={error.GetType().Name}"), lifetime.Token);
            if (ready && !lifetime.IsCancellationRequested && !Dispatcher.HasShutdownStarted)
                ConsoleView.QueueNativeStartupFromMainWindow();
        }
        finally
        {
            PreviewKeyDown -= Interact;
            PreviewMouseDown -= Interact;
            Closed -= CloseStartup;
        }

        bool Unattended() => !interrupted && !lifetime.IsCancellationRequested &&
            App.Config.Settings.CheckUpdatesBeforeAutoConnect && _updateWindow == null &&
            !ConsoleView.HasOpenOrConnectingRdp;

        async Task<bool> InstallAsync(IProgress<double> progress, CancellationToken token)
        {
            if (CloudUpdater.IsDevelopmentBuild || !Unattended()) return false;
            var endpoint = CloudUpdater.ConfiguredUpdateEndpoint;
            var experimental = CloudUpdater.IncludesExperimentalUpdates;
            bool Current() => !token.IsCancellationRequested && Unattended() &&
                endpoint == CloudUpdater.ConfiguredUpdateEndpoint && experimental == CloudUpdater.IncludesExperimentalUpdates;
            var release = await CheckUpdateAsync().WaitAsync(token);
            if (release == null || !Current() || !CloudUpdater.CanInstall(release)) return false;
            string? package = null;
            try
            {
                package = await CloudUpdater.DownloadAsync(release, progress, token);
                if (!Current() || Application.Current is not App app) return false;
                if (CloudUpdater.StartInstaller(package, release, loginUpdate: true) != null)
                {
                    ApplicationLog.Write("app", "startup_update stage=installer result=skipped");
                    return false;
                }
                package = null;
                app.ExitApp();
                return true;
            }
            finally { CloudUpdater.RemoveDownloadedPackage(package); }
        }
    }
}
