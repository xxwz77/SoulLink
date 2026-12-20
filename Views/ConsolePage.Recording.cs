using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Models;
using SoulLink.Relay;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private sealed record CaptureTarget(UserRow Row, Account Account, ModuleMessaging.RdpTarget Address,
        RdpClientBackend Backend, RdpSessionOperation.Session Login, RelayClient Relay);

    // Requests belong to a verified login. Switching tabs only cancels status reads.
    private sealed class CaptureControls(CaptureTarget target)
    {
        internal CaptureTarget Target { get; } = target;
        internal DesktopRecording.ConsoleBinding Recording { get; } =
            new(target.Account, target.Address, target.Backend, target.Login, target.Relay);
        internal RecordingSnapshot? Status;
        internal bool TakingShot, SavingReplay, ChangingRecording;
        internal string Receipt = "";
        internal Guid LastFinished;
        internal long ReadAfter;
        internal bool Selected => App.Config.Settings.RecordAccountIds?.Contains(Target.Address.Id) == true;
        internal bool CanSaveReplay => Selected && Status is { BufferEnabled: true } s &&
            (s.State == "legacy" || ((s.Ok || s.State == "failed") && s.BufferedSeconds > 0));
        internal bool CanStart => Selected && Status is { BufferEnabled: true, Active: false } s &&
            s.State != "legacy" && (s.Ok || s.State == "failed");
        internal bool CanStop => Selected && Status is
            { Ok: true, State: "recording", Owner: DesktopRecording.ManualOwner } s && s.RecordingId != Guid.Empty;
    }

    private IDisposable? _captureTick;
    private CaptureControls? _capture;
    private CancellationTokenSource? _captureRead;
    private const string EnableCaptureHint = "请在「RDP 设置 → 屏幕录制与网页远控」勾选此账号的「屏幕录制」。";

    private void StartCaptureWatch()
    {
        _captureTick ??= TickHub.Register("Console.Recording", 1, RefreshCaptureToolbar);
        RefreshCaptureToolbar();
    }

    private void StopCaptureWatch()
    {
        _captureTick?.Dispose();
        _captureTick = null;
        RefreshCaptureToolbar();
    }

    private CaptureTarget? ReadCaptureTarget(out string reason)
    {
        reason = "请选择已连接的本机 RDP 子会话。";
        if (_captureTick == null || !IsLoaded || !ViewOps.IsVisible || !AspectPageVisible ||
            _rdpStateOwner?.WindowState == WindowState.Minimized || _closedForNativeStartup ||
            _viewing is not { } row || !_rows.Contains(row) || !_openedIds.Contains(row.Account.Id))
            return null;

        var account = row.Account;
        if (App.IsCoopClient || !ReferenceEquals(account, WebServer.MessagingScreenshotAccount(account.Id)))
        {
            reason = "截图与录制仅适用于已授权的本机 RDP 子会话。";
            return null;
        }
        var login = HasNativeTab(row) ? ReadNativeLogoff(row)?.Owner.Windows : row.Console?.ReadCaptureLogin(account);
        if (login is not { Protocol: 2, State: "Active", LogonTime: > 0, Id: > 0 } ||
            _remoteMaskHostSession <= 0 || login.Id == _remoteMaskHostSession ||
            account.SessionId != 0 && account.SessionId != login.Id ||
            AccountStateCenter.Get(account.Id)?.SessionId != login.Id)
        {
            reason = "正在等待核实当前画面对应的 Windows 登录。";
            return null;
        }
        var relay = RelayClient.FindBySession(login.Id);
        if (relay == null || relay.AccountId != account.Id || relay.DeliverySessionLogon != login.LogonTime ||
            relay.DeliveryOwnerSid != login.OwnerSid || relay.RetiringForEngineUpdate)
        {
            reason = "此会话的采集代理尚未就绪，请检查投送状态。";
            return null;
        }
        return new(row, account, ModuleMessaging.RdpTarget.From(account), account.RdpBackend, login, relay);
    }

    private void CancelCaptureRead()
    {
        var previous = _captureRead;
        _captureRead = null;
        if (previous != null) _ = previous.CancelAsync();
    }

    private void RefreshCaptureToolbar()
    {
        var target = ReadCaptureTarget(out string reason);
        if (_capture?.Target != target)
        {
            CancelCaptureRead();
            _capture = null;
            if (target != null)
            {
                if (target.Row.Capture?.Target != target) target.Row.Capture = new(target);
                _capture = target.Row.Capture;
                _capture.Status = null;
            }
        }

        if (_capture is { Selected: false } disabled)
        {
            CancelCaptureRead();
            disabled.Status = null;
        }
        DrawCaptureControls(reason);
        if (_capture is not { Selected: true, ChangingRecording: false } current || _captureRead != null ||
            current.Status != null && TickHub.Ticks < current.ReadAfter) return;
        _ = ReadCaptureStatusAsync(current);
    }

    private async Task ReadCaptureStatusAsync(CaptureControls current)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(RdpSessionOperation.DesktopExitToken);
        _captureRead = request;
        try
        {
            RecordingSnapshot status;
            try { status = await DesktopRecording.StatusAsync(current.Target.Account, request.Token, current.Recording); }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
            catch (Exception ex) { status = new() { Message = "无法读取录制状态：" + ex.Message }; }

            if (request.IsCancellationRequested || request != _captureRead || current != _capture ||
                !current.Selected || current.Target != ReadCaptureTarget(out _)) return;
            current.Status = status;
            current.ReadAfter = TickHub.Ticks + (status.Active || status is { Ok: true, BufferedSeconds: 0 } ? 1 : 3);
            if (status.Owner == DesktopRecording.ManualOwner && status.State is "completed" or "failed" &&
                status.RecordingId != current.LastFinished)
            {
                current.LastFinished = status.RecordingId;
                current.Receipt = CaptureReceipt(status.State == "completed" ? "录制已保存" : "录制失败", status);
            }
            DrawCaptureControls("");
        }
        finally
        {
            if (_captureRead == request) _captureRead = null;
        }
    }

    private static string CaptureReceipt(string title, RecordingSnapshot result)
    {
        string message = string.IsNullOrWhiteSpace(result.Message) ? title : title + " · " + result.Message;
        return string.IsNullOrWhiteSpace(result.Directory) ? message : message + "\n" + result.Directory;
    }

    private static void SetCaptureButton(Button button, string label, bool enabled, string hint)
    {
        if (button.Content as string != label) button.Content = label;
        button.IsEnabled = enabled;
        if (button.ToolTip as string == hint) return;
        button.ToolTip = hint;
        AutomationProperties.SetHelpText(button, hint);
    }

    private void DrawCaptureControls(string reason)
    {
        var current = _capture;
        var status = current?.Status;
        bool canShot = current?.Target.Relay is { SupportsStillCapture: true, AgentPid: > 0, AgentSessionLogon: > 0 };
        SetCaptureButton(BtnConsoleScreenshot, current?.TakingShot == true ? "截图中…" : "截图",
            canShot && current?.TakingShot == false, current == null ? reason :
            canShot ? "保存当前会话的单张截图，无需开启录屏缓存。" : "当前代理不支持按需截图，请更新并重新投送代理。");

        string unavailable = current == null ? reason : !current.Selected ? EnableCaptureHint :
            status == null ? "正在读取录制状态…" : !status.Ok && status.State != "failed" ?
                (string.IsNullOrWhiteSpace(status.Message) ? "无法读取录制状态，请检查代理版本。" : status.Message) :
            !status.BufferEnabled ? "此账号的录屏缓存未启动，请检查投送状态和屏幕录制设置。" : "";
        string replayHint = status is { State: "legacy", BufferEnabled: true } ?
            $"旧版代理将保存当前回放缓存（上限 {status.KeepSeconds} 秒），不追加后续画面。" :
            unavailable.Length > 0 ? unavailable : current?.CanSaveReplay != true ?
            "正在等待首段录屏缓存，请稍后重试。" :
            $"保存当前全部回放缓存（约 {status!.BufferedSeconds} 秒，上限 {status.KeepSeconds} 秒），不追加后续画面。";
        SetCaptureButton(BtnConsoleReplay, current?.SavingReplay == true ? "保存中…" : "保存回放",
            current is { CanSaveReplay: true, SavingReplay: false }, replayHint);

        bool changing = current?.ChangingRecording == true;
        if (status is { Active: true })
        {
            bool manual = status.Owner == DesktopRecording.ManualOwner;
            bool recording = status.State == "recording";
            var elapsed = DateTime.UtcNow - status.StartedUtc;
            string duration = status.StartedUtc == default || elapsed < TimeSpan.Zero ? "" : " " + elapsed.ToString(@"hh\:mm\:ss");
            string label = !recording || changing ? "正在保存…" : manual ? "停止录制" : "任务录制中";
            SetCaptureButton(BtnConsoleRecord, label + duration,
                current?.CanStop == true && !changing,
                !recording || changing ? "正在结束录制并保存文件。" :
                manual ? "停止并保存此会话的手动录制。" : "其他任务正在录制，控制台不能停止该任务。");
        }
        else
        {
            SetCaptureButton(BtnConsoleRecord, changing ? "启动中…" : "开始录制", current?.CanStart == true && !changing,
                current?.CanStart == true ? "从现在开始录制，最长 120 分钟。回放缓存继续保留。" : unavailable);
        }

        string receipt = current?.Receipt ?? "";
        BtnConsoleReceipt.Visibility = receipt.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (BtnConsoleReceipt.ToolTip as string == receipt) return;
        ConsoleReceiptLabel.Text = receipt.Split('\n')[0];
        BtnConsoleReceipt.ToolTip = receipt;
        AutomationProperties.SetName(BtnConsoleReceipt, receipt);
    }

    private void ConsoleReceipt_Click(object sender, RoutedEventArgs e)
    {
        if (_capture is not { } current || current.Target != ReadCaptureTarget(out _)) return;
        ThemedMessage.Info(Window.GetWindow(this), current.Target.Account.Caption + " · 截图与录制", current.Receipt);
    }

    private async void ConsoleCapture_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { IsEnabled: true, IsVisible: true } button ||
            _capture is not { } current || current.Target != ReadCaptureTarget(out _))
        {
            RefreshCaptureToolbar();
            return;
        }

        var target = current.Target;
        var account = target.Account;
        var status = current.Status;
        bool shot = button == BtnConsoleScreenshot;
        bool replay = button == BtnConsoleReplay;
        bool stop = !shot && !replay && status?.Active == true;
        if (!shot && !(replay ? current.CanSaveReplay : stop ? current.CanStop : current.CanStart))
        {
            RefreshCaptureToolbar();
            return;
        }

        if (shot) current.TakingShot = true;
        else if (replay) current.SavingReplay = true;
        else
        {
            CancelCaptureRead();
            current.ChangingRecording = true;
        }
        DrawCaptureControls("");
        string action = shot ? "截图" : replay ? "保存回放" : stop ? "停止录制" : "开始录制";
        var ct = RdpSessionOperation.DesktopExitToken;
        try
        {
            if (shot)
            {
                string tag = FlowRunner.UserTagOf(account.Id, App.Config);
                string path = await ModuleMessaging.SaveConsoleScreenshotAsync(account.Id, target.Login, tag,
                    () => current == _capture && target == ReadCaptureTarget(out _), ct);
                current.Receipt = "截图已保存\n" + path;
            }
            else
            {
                var result = replay ? await DesktopRecording.SaveReplayAsync(account, ct, current.Recording) :
                    stop ? await DesktopRecording.StopAsync(current.Recording, status!.RecordingId, ct) :
                    await DesktopRecording.StartAsync(current.Recording, ct);
                if (!replay) current.Status = result.Ok ? result : null;
                string title = !result.Ok ? action + "失败" : replay ? "回放已保存" :
                    !stop ? "录制已开始" : result.Active ? "录制正在保存" : "录制已保存";
                current.Receipt = CaptureReceipt(title, result);
            }
        }
        catch (OperationCanceledException) { current.Receipt = action + "已取消，请检查会话和权限。"; }
        catch (Exception ex) { current.Receipt = action + "失败：" + ex.Message; }
        finally
        {
            if (shot) current.TakingShot = false;
            else if (replay) current.SavingReplay = false;
            else
            {
                current.ChangingRecording = false;
                current.ReadAfter = 0;
            }
            if (current == _capture) RefreshCaptureToolbar();
        }
    }
}
