using System;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

internal readonly record struct RdpRenderConnection(Account Account, string Host, int Port, string User,
    string Password, int Width, int Height, int ColorDepth, nint Parent)
{
    internal bool HardwareDecode { get; init; }
    internal RdpGraphicsCodecMode GraphicsCodecMode { get; init; }
    internal RdpHardwareAdapterPreference HardwareAdapterPreference { get; init; }
    internal bool ForceSoftwareAvcRuntime { get; init; }
}

internal interface IExperimentalRdpRender
{
    bool HasRenderClient { get; }
    bool HasHardwareDecodeClient => false;
    bool HasHardwareAdapterPreferences => false;
    Task<RdpHardwareDecodeAdapters> GetHardwareDecodeAdaptersAsync(CancellationToken cancellationToken) =>
        Task.FromResult(RdpHardwareDecodeAdapters.None);
    bool HasPauseMaskSettings => false;
    bool HasCodecPreferences => false;
    bool HasNativePresenter => false;
    IExperimentalRdpRenderClient CreateRenderClient();
}

internal interface IExperimentalRdpRenderClient
{
    event Action? StateChanged;
    int EffectiveState { get; }
    bool HasPresentedFrame { get; }
    string? ReceivedGraphicsCodecs => null;
    string? PresenterStatus => null;
    double? PresentedFramesPerSecond => null;
    bool HardwareDecodeRequested => false;
    bool HardwareDecodeConfirmed => false;
    int BgiActivity { get; }
    RdpRenderMode CurrentMode { get; }
    bool WaitingToApplyStartupMode => false;
    bool LiveOverride => false;
    RdpRemoteMaskSession.Status RemoteMaskStatus => RdpRemoteMaskSession.Status.Off;
    nint InputWindow => 0;
    Task<bool> ConnectAsync(RdpRenderConnection connection, CancellationToken cancellationToken);
    bool SetMode(RdpRenderMode mode);
    void SetTuning(int reducedFrameRate, int bgiIdleSeconds) { }
    void SetInputIdleSeconds(int seconds) { }
    void SetScaleMode(int mode);
    bool SetKeyboardHookMode(int mode) => false;
    void NotifyViewportShown();
    void NotifyViewportClick() { }
    void RequestInputFocus() { }
    void SetHostFullScreen(bool fullScreen) { }
    Task CloseAsync();
}
