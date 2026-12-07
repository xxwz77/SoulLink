using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Plugins.FreeRdp;

internal static class RdpWakeClock
{
    // The native SDL viewer uses this exact clock. Environment.TickCount64 can
    // use a different resolution on current Windows runtimes.
    [DllImport("kernel32.dll", ExactSpelling = true)]
    internal static extern long GetTickCount64();
}

internal sealed partial class RdpRenderClient
{
    private const string WakeEventEnvironment = "SOULLINK_RDP_WAKE_EVENT";
    private const string MaskRemovalTicketProperty = "SoulLink.Dev.Rdp.MaskRemovalTicket.v1";
    private const string WakeEventProtocolProperty = "SoulLink.Dev.Rdp.WakeEventProtocol.v1";
    private static readonly uint MaskGoneMessage = RegisterWindowMessage("SoulLink.Dev.Rdp.MaskGone.v1");
    private WakeEvent? _wakeEvent;
    private RemovalWatch? _removalWatch;

    private sealed record RemovalWatch(WakeEvent Event, Process Process, nint Window, long Ticket,
        FreeRdpMaskLease.Removal Removal);

    private void OpenWakeEvent(ProcessStartInfo start)
    {
        start.Environment.Remove(WakeEventEnvironment);
        try
        {
            var name = @"Local\SoulLink.Dev.Rdp.Wake." + Guid.NewGuid().ToString("N");
            _wakeEvent = new WakeEvent(name, Dispatcher.CurrentDispatcher, OnWakeEvent);
            start.Environment[WakeEventEnvironment] = name;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            ApplicationLog.Write("RDP", $"FreeRDP 唤醒事件不可用 · 使用原有节拍 · {ex.GetType().Name}", _sessionName);
        }
    }

    private void CloseWakeEvent()
    {
        _removalWatch = null;
        var channel = _wakeEvent;
        _wakeEvent = null;
        channel?.Dispose();
    }

    private void OnWakeEvent(WakeEvent channel)
    {
        if (!ReferenceEquals(channel, _wakeEvent) || _closing || _displayRecoveryCancellation != null
            || _window == 0 || _process is not { } process || process.HasExited
            || GetWindowThreadProcessId(_window, out uint pid) == 0 || pid != process.Id)
            return;

        int state = ReadProperty(ReadyProperty) == 1 ? ReadProperty(StateProperty) : 0;
        long ticket = ReadCounter(MaskRemovalTicketProperty);
        if (ticket != 0 && ReadProperty(RemoteMaskWantedProperty) == 0)
        {
            if (IsMaskRecoveryState(state))
            {
                bool graphics = ReadProperty(FirstFrameProperty) == 1 ||
                    _mode == RdpRenderMode.Auto && ReadCounter(ReceivedFramesProperty) > 0;
                var status = UpdateRemoteMask(state, graphics);
                RecordMaskRemovalDelay(state, status);
                if (status != RemoteMaskStatus)
                {
                    RemoteMaskStatus = status;
                    StateChanged?.Invoke();
                }
            }
        }
        else if (state > 0 && state != EffectiveState)
        {
            // Publish the new render state immediately when native completes the wake.
            Tick();
            return;
        }
        RecordWakeProgress();
    }

    private void ObservePendingRemoval(long ticket)
    {
        if (ticket == 0 || _remoteMask?.PendingRemoval is not { } removal ||
            _wakeEvent is not { } channel || _process is not { } process)
            return;

        var watch = new RemovalWatch(channel, process, _window, ticket, removal);
        if (watch == _removalWatch) return;
        _removalWatch = watch;
        _ = DispatchRemovalAsync(watch);
    }

    private async Task DispatchRemovalAsync(RemovalWatch watch)
    {
        try { await watch.Removal.Work.ConfigureAwait(false); }
        catch (Exception) when (watch.Removal.Work.IsFaulted || watch.Removal.Work.IsCanceled) { return; }
        _ = watch.Event.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (_closing || _removalWatch != watch || !ReferenceEquals(_wakeEvent, watch.Event)
                || !ReferenceEquals(_process, watch.Process) || _window != watch.Window
                || !ReferenceEquals(_remoteMask?.PendingRemoval, watch.Removal)
                || ReadCounter(MaskRemovalTicketProperty) != watch.Ticket)
                return;
            OnWakeEvent(watch.Event);
        }));
    }

    private bool PostMaskGone(long ticket, FreeRdpMaskLease.Removal? confirmedRemoval)
    {
        if (ReadProperty(WakeEventProtocolProperty) != 1)
            return Post(RemoteMaskGateMessage, (int)MaskGate.Gone);
        if (ticket == 0 || ReadCounter(MaskRemovalTicketProperty) != ticket ||
            ReadProperty(RemoteMaskWantedProperty) != 0)
            return false;
        long postedAt = RdpWakeClock.GetTickCount64();
        if (!Post(MaskGoneMessage, (nint)ticket)) return false;
        if (confirmedRemoval != null)
        {
            string stop = confirmedRemoval.StopSentAt > 0 ? $"Stop tick {confirmedRemoval.StopSentAt}" : "未记录 Stop";
            string confirmation = confirmedRemoval.HiddenAckAt > 0 ? $"Hidden ACK tick {confirmedRemoval.HiddenAckAt}"
                : "原助手已退出，未收到 Hidden ACK";
            ApplicationLog.Write("RDP",
                $"FreeRDP 撤罩时序 · 票据 {ticket} · {stop} · {confirmation} · 通知 SDL tick {postedAt}", _sessionName);
        }
        return true;
    }

    private void AppendWakeTrace(List<string> stages)
    {
        long start = ReadCounter("SoulLink.Dev.Rdp.WakeStartTick.v1");
        if (start <= 0) return;
        stages.Add($"起始 tick {start}");
        long ticket = ReadCounter("SoulLink.Dev.Rdp.WakeRemovalTicket.v1");
        if (ticket > 0) stages.Add($"撤罩票据 {ticket}");
        void AppendTick(string stage, string property)
        {
            long tick = ReadCounter(property);
            if (tick >= start) stages.Add($"{stage} tick {tick}");
        }
        AppendTick("SDL 撤罩", "SoulLink.Dev.Rdp.WakeGoneTick.v1");
        AppendTick("恢复请求", "SoulLink.Dev.Rdp.WakeResumeTick.v1");
        AppendTick("整刷请求", "SoulLink.Dev.Rdp.WakeRefreshTick.v1");
        AppendTick("首 RDPGFX SurfaceCommand", "SoulLink.Dev.Rdp.WakeSurfaceCommandTick.v1");
        AppendTick("首 SurfaceCommand 处理结束", "SoulLink.Dev.Rdp.WakeSurfaceCommandDoneTick.v1");
        AppendTick("首 GDI 绘制", "SoulLink.Dev.Rdp.WakeGdiPaintTick.v1");
        AppendTick("新帧提交", "SoulLink.Dev.Rdp.WakePresentTick.v1");
    }

    private sealed class WakeEvent : IDisposable
    {
        private readonly EventWaitHandle _signal;
        private readonly RegisteredWaitHandle _registration;
        private int _queued;

        internal Dispatcher Dispatcher { get; }

        internal WakeEvent(string name, Dispatcher dispatcher, Action<WakeEvent> observed)
        {
            Dispatcher = dispatcher;
            _signal = new EventWaitHandle(false, EventResetMode.AutoReset, name, out bool created);
            try
            {
                if (!created) throw new IOException("Wake event already exists.");
                _registration = ThreadPool.RegisterWaitForSingleObject(_signal, (_, _) =>
                {
                    if (Interlocked.Exchange(ref _queued, 1) != 0) return;
                    dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
                    {
                        Volatile.Write(ref _queued, 0);
                        observed(this);
                    }));
                }, null, Timeout.Infinite, executeOnlyOnce: false);
            }
            catch
            {
                _signal.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            _registration.Unregister(null);
            _signal.Dispose();
        }
    }
}
