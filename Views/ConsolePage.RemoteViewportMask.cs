using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Models;
using SoulLink.Services;
using MaskStatus = SoulLink.Services.RdpRemoteMaskSession.Status;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private sealed record RemoteMaskTarget(UserRow Row, Account Account, ModuleMessaging.RdpTarget Address,
        RdpClientBackend Backend, RdpSessionOperation.Session Login);

    private sealed class RemoteMaskOperation(RemoteMaskTarget target, RdpRemoteMaskLease lease)
    {
        internal RemoteMaskTarget Target { get; } = target;
        internal RdpRemoteMaskLease Lease { get; } = lease;
        internal bool Requested { get; set; } = true;
        internal DevGraphicsMode? PauseMode { get; init; }
        internal bool Automatic => PauseMode.HasValue;
        internal bool WasVisible { get; set; }
        internal bool ConfirmedRemoval { get; set; }
        internal MaskStatus Status { get; set; }
        internal Task<bool>? ObservedRemoval { get; set; }
        internal NativeTabLiveView? BlockedView { get; set; }
        internal string? EndReason { get; set; }
        internal string Summary { get; set; } = "";
        internal string Detail { get; set; } = "";
    }

    private sealed record RemoteMaskReceipt(RdpSessionOperation.Session Login, string Summary, string Detail);
    private readonly record struct RemoteMaskControlState(bool Automatic, bool Requested, bool Enabled, bool HasAction,
        MaskStatus? Status, int? SessionId, string Summary, string Detail, bool FrontendPause = false);

    private Account? _preferredRemoteMaskSettingsAccount;
    private readonly int _remoteMaskHostSession = SessionService.CurrentSessionId;
    private readonly Dictionary<UserRow, RemoteMaskOperation> _remoteMasks = new();
    private readonly Dictionary<UserRow, RemoteMaskReceipt> _remoteMaskReceipts = new();
    private readonly Dictionary<Button, (UserRow Row, Func<bool> UsesInfoBar)> _remoteMaskTileButtons = new();
    private readonly RdpRemoteMaskRetirements _remoteMaskRetirements = new();
    private IDisposable? _remoteMaskTick;

    private void WireRemoteViewportMask()
    {
        GeneralSettingsPanel.RemoteViewportMaskChanged += (account, requested) =>
            SetRemoteViewportMask(_rows.Find(row => ReferenceEquals(row.Account, account)), requested);
        Loaded += (_, _) => RefreshRemoteViewportMask();
        Unloaded += (_, _) => _ = CloseRemoteViewportMaskAsync();
    }

    private void CaptureRemoteMaskSettingsTarget()
    {
        if (_viewing is { } selected) _preferredRemoteMaskSettingsAccount = selected.Account;
    }

    private void ToggleRemoteViewportMask_Click(object sender, RoutedEventArgs e)
    {
        if (_viewing is { } row) ToggleRemoteViewportMask(row);
    }

    private void BindRemoteMaskButton(Button button, UserRow row) =>
        BindRemoteMaskButton(button, row, () => UseTileConnectionCommands(row));

    private void BindRemoteMaskButton(Button button, UserRow row, Func<bool> usesInfoBar)
    {
        AutomationProperties.SetAutomationId(button, "RdpTileRemoteViewportMask-" + row.Account.Id);
        ToolTipService.SetShowOnDisabled(button, true);
        button.Click += (_, e) =>
        {
            e.Handled = true;
            if (button.IsVisible && button.IsEnabled && UsesTileMaskButton(usesInfoBar))
                ToggleRemoteViewportMask(row);
        };
        void Register()
        {
            _remoteMaskTileButtons[button] = (row, usesInfoBar);
            RefreshRemoteMaskToolbar();
        }
        button.Loaded += (_, _) => Register();
        button.Unloaded += (_, _) => _remoteMaskTileButtons.Remove(button);
        if (button.IsLoaded) Register();
    }

    private bool UsesTileMaskButton(Func<bool> usesInfoBar) =>
        !_isFullScreen && CurrentLayoutMode != ConsoleLayoutMode.Single && usesInfoBar();

    private void ToggleRemoteViewportMask(UserRow row)
    {
        var state = ReadRemoteMaskControlState(row);
        if (state.Enabled && (state.Automatic || RdpRemoteMaskSession.SupportsManualSwitch(row.Account.RdpBackend))) SetRemoteViewportMask(row, !state.Requested);
    }

    private void SetRemoteViewportMask(UserRow? row, bool requested)
    {
        if (_closedForNativeStartup || row == null || !RdpRemoteMaskSession.UsesSessionHelper(row.Account.RdpBackend)) return;
        _remoteMasks.TryGetValue(row, out var existing);
        if (!RdpRemoteMaskSession.SupportsManualSwitch(row.Account.RdpBackend))
        {
            if (CanConfigureRemoteMask(row) && row.Account.RdpAutomaticMaskEnabled != requested)
            {
                row.Account.RdpAutomaticMaskEnabled = requested;
                ConfigStore.Save(App.Config);
                if (!requested && existing is { PauseMode: DevGraphicsMode.Auto })
                    ReadNativeRemoteMaskView(row)?.RefreshAfterAutomaticMaskDisabled(existing);
            }
        }
        else if (!requested)
        {
            if (existing != null) existing.Requested = false;
        }
        else if (existing == null)
        {
            TryStartRemoteMask(row);
        }
        RefreshRemoteViewportMask();
    }

    private RemoteMaskOperation? TryStartRemoteMask(UserRow row, DevGraphicsMode? pauseMode = null)
    {
        if (ReadRemoteMaskLogin(row) is not { } login || HasOtherRemoteMaskInSession(row, login.Id)) return null;

        var account = row.Account;
        var target = new RemoteMaskTarget(row, account, ModuleMessaging.RdpTarget.From(account), account.RdpBackend, login);
        var role = new SelectedRdpMaskRole(account, login, Dispatcher, () =>
            _remoteMasks.TryGetValue(row, out var current) && current.Requested &&
            ReferenceEquals(current.Target, target) && RetainsRemoteMaskTarget(target) &&
            ReadRemoteMaskLogin(row) is { } now && SelectedRdpMaskRole.SameLogin(login, now) &&
            MaskCanShow(current, ReadNativeRemoteMaskView(row)?.ReadPresentation()));
        var operation = new RemoteMaskOperation(target, new(role, RdpRemoteMaskHelper.Open, manual: true))
        {
            PauseMode = pauseMode
        };
        _remoteMaskReceipts.Remove(row);
        _remoteMasks.Add(row, operation);
        _remoteMaskTick ??= TickHub.Register("RdpRemoteMask", 1, RefreshRemoteViewportMask);
        return operation;
    }

    private static bool IsAutomaticMaskMode(UserRow row, NativeTabPresentationStatus? picture, RemoteMaskOperation? operation) =>
        row.Account.RdpBackend == RdpClientBackend.SoulLink &&
        (picture is { Requested: DevGraphicsMode.Auto } || picture == null && operation?.PauseMode == DevGraphicsMode.Auto);

    private static bool UseFrontendMask(DevGraphicsMode? mode, NativeTabPresentationStatus? picture) =>
        mode == DevGraphicsMode.Hidden || mode == DevGraphicsMode.Auto &&
            picture is not { RemotePauseSupported: true, AutoTransportMaskPreferred: true };

    private static RdpPauseMaskOptions? ReadAutomaticMaskStyle(Account account, bool frontendOnly)
    {
        var style = App.Config.Settings.GetRdpPauseMask(frontendOnly, account);
        return (account.RdpAutomaticMaskEnabled ?? style.Enabled) ? style with { Enabled = true } : null;
    }

    private static RdpPauseMaskOptions? ReadRemoteMaskStyle(Account account, DevGraphicsMode? mode, bool frontendOnly)
    {
        if (mode == DevGraphicsMode.Auto) return ReadAutomaticMaskStyle(account, frontendOnly);
        var style = App.Config.Settings.GetRdpPauseMask(frontendOnly, account);
        return mode switch
        {
            DevGraphicsMode.Hidden when style.Enabled => style,
            null => style with { Enabled = true },
            _ => null
        };
    }

    private bool CanConfigureRemoteMask(UserRow row) =>
        App.Config.Accounts.Contains(row.Account) && AccountScope.IsAllowed(row.Account) &&
        AccountScope.UsesLocalDelivery(row.Account) && !AccountScope.IsPrimaryUser(row.Account);

    private NativeTabLiveView? ReadNativeRemoteMaskView(UserRow row) =>
        _nativeTabs.TryGetValue(row.Account.Id, out var tab) && ReferenceEquals(tab.Row, row) && OwnsNativeTab(tab)
            ? tab.Live : null;

    private RdpSessionOperation.Session? ReadRemoteMaskLogin(UserRow? row)
    {
        if (row == null || !RdpRemoteMaskSession.UsesSessionHelper(row.Account.RdpBackend) ||
            !_rows.Contains(row) || !_openedIds.Contains(row.Account.Id) || !CanConfigureRemoteMask(row))
            return null;

        RdpSessionOperation.Session? login;
        if (HasNativeTab(row))
        {
            var tab = _nativeTabs[row.Account.Id];
            login = OwnsNativeTab(tab) && tab.Live?.ReadRemoteMaskOwner() is { } owner &&
                owner.Peer.Approval.Target == tab.Target ? owner.Windows : null;
        }
        else
        {
            login = row.Console?.ReadRemoteMaskLogin(row.Account);
        }
        return login is { State: "Active", LogonTime: > 0, Protocol: 2 } &&
            _remoteMaskHostSession > 0 && login.Id != _remoteMaskHostSession &&
            (row.Account.SessionId == 0 || row.Account.SessionId == login.Id) ? login : null;
    }

    private bool RetainsRemoteMaskTarget(RemoteMaskTarget target) =>
        _rows.Contains(target.Row) && _openedIds.Contains(target.Account.Id) &&
        ReferenceEquals(target.Row.Account, target.Account) && CanConfigureRemoteMask(target.Row) &&
        target.Backend == target.Account.RdpBackend && target.Address == ModuleMessaging.RdpTarget.From(target.Account);

    private bool HasOtherRemoteMaskInSession(UserRow row, int sessionId) =>
        _remoteMasks.Values.Any(value => !ReferenceEquals(value.Target.Row, row) && value.Target.Login.Id == sessionId);

    private void OnRemoteMaskPresentationChanged(UserRow row)
    {
        if (_remoteMasks.ContainsKey(row) || _showGeneralSettings ||
            ReadNativeRemoteMaskView(row)?.ReadPresentation() is { Requested: DevGraphicsMode.Auto or DevGraphicsMode.Hidden })
            RefreshRemoteViewportMask();
        else
            RefreshRemoteMaskToolbar();
    }

    private void RefreshRemoteViewportMask()
    {
        if (_closedForNativeStartup || !IsLoaded) return;
        foreach (var operation in _remoteMasks.Values.ToArray())
            UpdateRemoteMaskLease(operation);
        bool awaitingLogin = false;
        foreach (var tab in _nativeTabs.Values.ToArray())
        {
            if (tab.Account.RdpBackend != RdpClientBackend.SoulLink || _remoteMasks.ContainsKey(tab.Row) || !OwnsNativeTab(tab) || !CanConfigureRemoteMask(tab.Row) ||
                tab.Live?.ReadPresentation() is not { Freeze: NativeTabFreezeState.Retained } pause ||
                pause.Requested is not (DevGraphicsMode.Auto or DevGraphicsMode.Hidden) ||
                ReadRemoteMaskStyle(tab.Account, pause.Requested, UseFrontendMask(pause.Requested, pause)) == null)
                continue;
            if (TryStartRemoteMask(tab.Row, pause.Requested) is { } started) UpdateRemoteMaskLease(started);
            else awaitingLogin = true;
        }
        // The Windows login can become verifiable after the picture has already stopped changing.
        if (awaitingLogin)
            _remoteMaskTick ??= TickHub.Register("RdpRemoteMask", 1, RefreshRemoteViewportMask);
        else if (_remoteMasks.Count == 0)
        {
            _remoteMaskTick?.Dispose();
            _remoteMaskTick = null;
        }
        foreach (var obsolete in _remoteMaskReceipts.Keys.Where(row => !_rows.Contains(row)).ToArray())
            _remoteMaskReceipts.Remove(obsolete);

        if (!IsVisible) return;
        if (_showGeneralSettings)
        {
            var settingsRows = _rows.Where(CanConfigureRemoteMask).ToArray();
            GeneralSettingsPanel.SetRemoteViewportMaskAccounts(settingsRows.Select(row => row.Account).ToArray(),
                _preferredRemoteMaskSettingsAccount);
            _preferredRemoteMaskSettingsAccount = null;
            foreach (var row in settingsRows)
            {
                var state = ReadRemoteMaskControlState(row);
                bool native = row.Account.RdpBackend == RdpClientBackend.SoulLink;
                GeneralSettingsPanel.SetRemoteViewportMaskState(row.Account, native,
                    native && !state.Automatic ? ReadAutomaticMaskStyle(row.Account, frontendOnly: true) != null : state.Requested,
                    native ? CanConfigureRemoteMask(row) : state.Enabled,
                    native && !state.Automatic && !state.FrontendPause ? "按此账号的画面暂停策略自动显示远端遮罩。" : MaskStatusText(state));
            }
        }

        RefreshRemoteMaskToolbar();
    }

    private RemoteMaskControlState ReadRemoteMaskControlState(UserRow row)
    {
        if (!RdpRemoteMaskSession.UsesSessionHelper(row.Account.RdpBackend))
            return new(false, false, false, false, null, null, "", "");
        _remoteMasks.TryGetValue(row, out var operation);
        var picture = ReadNativeRemoteMaskView(row)?.ReadPresentation();
        bool automatic = IsAutomaticMaskMode(row, picture, operation);
        bool frontendPause = row.Account.RdpBackend == RdpClientBackend.SoulLink &&
            (picture is { Requested: DevGraphicsMode.Hidden } || picture == null && operation?.PauseMode == DevGraphicsMode.Hidden);
        bool requested = automatic ? ReadAutomaticMaskStyle(row.Account, UseFrontendMask(DevGraphicsMode.Auto, picture)) != null
            : operation?.Requested == true;
        bool canConfigureAuto = automatic && CanConfigureRemoteMask(row);
        if (operation != null)
            return new(automatic, requested, automatic ? canConfigureAuto : !frontendPause && operation.Requested, true, operation.Status,
                operation.Target.Login.Id, operation.Summary, operation.Detail, frontendPause);

        var login = ReadRemoteMaskLogin(row);
        bool occupied = login != null && HasOtherRemoteMaskInSession(row, login.Id);
        bool canStart = login != null && !occupied;
        _remoteMaskReceipts.TryGetValue(row, out var receipt);
        if (receipt != null && (login == null || !SelectedRdpMaskRole.SameLogin(receipt.Login, login))) receipt = null;
        if (frontendPause)
        {
            bool enabled = ReadRemoteMaskStyle(row.Account, DevGraphicsMode.Hidden, frontendOnly: true) != null;
            string summary = !enabled ? "已关闭" : occupied ? "会话已占用" : login == null ? "等待会话核验" : "等待冻结";
            string pauseDetail = !enabled ? "此账号已关闭前端停渲染遮罩。" : "前端停渲染后显示此账号的远端遮罩。";
            return new(false, enabled, false, true, null, login?.Id, summary, pauseDetail, true);
        }
        if (automatic)
        {
            var (summary, automaticDetail) = !requested
                ? (receipt?.Summary ?? "", receipt?.Detail ?? "自动遮罩已关闭。")
                : occupied
                    ? ("会话已占用", "同一 Windows 会话已由另一个账号标签控制遮罩。")
                    : login == null
                        ? ("等待会话核验", "等待核验此账号的 Windows 会话。")
                        : IdleAutomaticMaskStatus(picture, receipt?.Summary == "远端已撤除");
            return new(true, requested, canConfigureAuto, canConfigureAuto, null, login?.Id, summary, automaticDetail);
        }
        if (occupied)
            return new(false, false, false, false, null, login?.Id, "", "同一 Windows 会话已由另一个账号标签控制遮罩。");
        if (receipt != null)
            return new(false, false, canStart, canStart, null, receipt.Login.Id, receipt.Summary, receipt.Detail);
        string detail = login == null ? "连接并核验此账号的 Windows RDP 会话后可开启遮罩。" : "远端遮罩已关闭。";
        return new(false, false, canStart, canStart, null, login?.Id, "", detail);
    }

    private static string MaskStatusText(RemoteMaskControlState state) =>
        state.SessionId is int id ? $"Windows 会话 {id} · {state.Detail}" : state.Detail;

    private void UpdateRemoteMaskLease(RemoteMaskOperation operation)
    {
        var target = operation.Target;
        var login = ReadRemoteMaskLogin(target.Row);
        var native = ReadNativeRemoteMaskView(target.Row);
        var picture = native?.ReadPresentation();
        bool frontendOnly=UseFrontendMask(operation.PauseMode,picture);
        var style=ReadRemoteMaskStyle(target.Account,operation.PauseMode,frontendOnly);
        string appearance=frontendOnly?"前端停绘遮罩":operation.Automatic?"停传遮罩":"远端遮罩";
        bool retained = RetainsRemoteMaskTarget(target);
        if (operation.Requested && (!retained ||
            login != null && !SelectedRdpMaskRole.SameLogin(target.Login, login)))
        {
            operation.Requested = false;
            operation.EndReason = "该账号的画面已关闭或 Windows 登录已变化。";
        }
        if (operation.Requested && operation.PauseMode is { } mode &&
            (picture != null && picture.Value.Requested != mode || style == null))
        {
            operation.Requested = false;
            operation.EndReason = picture != null && picture.Value.Requested != mode ? "已退出当前画面暂停模式。" : "已关闭此会话的遮罩策略。";
        }

        bool canShow = operation.Requested && login != null && MaskCanShow(operation, picture);
        bool nextLogin = SelectedRdpMaskRole.IsNewLogin(target.Login, login, retained);
        if (native != null && operation.Automatic && !nextLogin && (canShow || operation.Status != MaskStatus.Off))
            SetAutoMaskInputGuard(operation, native);
        var status = operation.Lease.Update(canShow, target.Login.Id, frontendOnly,
            style??RdpPauseMaskOptions.Default, out var marker, out var confirmedRemoval,
            operation.Automatic && native != null && style != null
                ? () => native.PrepareRemoteMaskFrame(operation, frontendOnly, style) : null,
            confirmPresentation: operation.Automatic);
        var maskFrame = operation.Automatic && native != null
            ? native.TrackRemoteMaskFrame(operation, canShow && status is MaskStatus.Waiting or MaskStatus.Visible,
                marker, operation.Lease.PresentationRepaintSentAt)
            : NativeRemoteMaskFrameState.Off;
        if (status == MaskStatus.Visible && native?.RemoteMaskFrameRepaintNotBefore(operation) is long notBefore)
            operation.Lease.RequestPresentationRepaint(notBefore);
        if (operation.Automatic && operation.BlockedView != null)
        {
            // The row can be reused while the old helper is still retiring. A receipt only
            // belongs to that lease. Recheck the live view before touching its input guard.
            bool removed = status == MaskStatus.Off;
            if (removed && native == null ||
                SelectedRdpMaskRole.CanReleaseInput(target.Login, login, retained, removed,
                    ReferenceEquals(operation.BlockedView, native)))
                SetAutoMaskInputGuard(operation, null);
            else if (status == MaskStatus.Off)
                status = MaskStatus.Unavailable;
        }
        operation.Status = status;
        var removal = operation.Lease.PendingRemoval?.Work;
        if (!ReferenceEquals(operation.ObservedRemoval, removal))
        {
            operation.ObservedRemoval = removal;
            if (removal != null) _ = RefreshAfterMaskRemovalAsync(operation, removal);
        }
        if (confirmedRemoval != null)
        {
            operation.ConfirmedRemoval |= operation.WasVisible || confirmedRemoval.HiddenAckAt > 0;
            operation.WasVisible = false;
        }
        operation.WasVisible |= status == MaskStatus.Visible;
        (operation.Summary, operation.Detail) = status switch
        {
            MaskStatus.Visible when maskFrame == NativeRemoteMaskFrameState.Waiting =>
                ("等待遮罩帧", $"远端助手已显示{appearance}，正在等待此连接呈现遮罩帧。"),
            MaskStatus.Visible when maskFrame == NativeRemoteMaskFrameState.TimedOut =>
                ("遮罩帧未确认", "远端助手已确认显示，本机未在时限内确认遮罩帧。"),
            MaskStatus.Visible when maskFrame == NativeRemoteMaskFrameState.Presented =>
                ("遮罩已显示", "当前连接已呈现远端传回的遮罩画面。"),
            MaskStatus.Visible when operation.Automatic =>
                ("遮罩帧未确认", "远端助手已确认显示，等待当前连接的本机画面。"),
            MaskStatus.Visible => ("远端已显示", $"远端助手已确认{appearance}显示。"),
            MaskStatus.Waiting => ("等待显示", $"正在等待远端助手确认{appearance}显示。"),
            MaskStatus.Removing => ("等待撤除", operation.Automatic
                ? "正在等待远端助手确认撤罩，确认后可接管键鼠。" : "正在等待远端助手确认撤罩。"),
            MaskStatus.Unavailable when removal != null || !canShow => ("撤除未确认", "尚未确认远端遮罩已撤除。"),
            MaskStatus.Unavailable when operation.Lease.ConfirmedHiddenAfterFailure =>
                ("遮罩已撤除", $"远端助手已撤罩。{operation.Lease.Failure}。"),
            MaskStatus.Unavailable when operation.Lease.PreviouslyConfirmed =>
                ("续订未确认", operation.Lease.Failure ?? "遮罩曾显示，正在等待本次续订回执。"),
            MaskStatus.Unavailable => ("助手未确认", operation.Lease.Failure ?? "远端助手尚未确认遮罩显示。"),
            _ when operation.Requested && login == null => ("等待重连", "等待此账号重新连接到原 Windows 登录。"),
            _ when operation.Requested && operation.Automatic => IdleAutomaticMaskStatus(picture, operation.ConfirmedRemoval),
            _ when operation.ConfirmedRemoval => ("远端已撤除", "已确认远端遮罩撤除。"),
            _ => ("", operation.EndReason ?? "远端遮罩已关闭。")
        };
        if (!operation.Requested && status == MaskStatus.Off)
        {
            _remoteMasks.Remove(target.Row);
            _remoteMaskReceipts[target.Row] = new(target.Login, operation.Summary, operation.Detail);
        }
    }

    private static (string Summary, string Detail) IdleAutomaticMaskStatus(NativeTabPresentationStatus? picture,
        bool confirmedRemoval) => picture?.Freeze switch
    {
        NativeTabFreezeState.Settling or NativeTabFreezeState.WaitingForFirst =>
            ("等待冻结", "等待此会话确认画面冻结后显示遮罩。"),
        NativeTabFreezeState.TimedOut => ("冻结未确认", "此会话已恢复刷新，下次空闲冻结后再显示遮罩。"),
        _ when confirmedRemoval => ("远端已撤除", "已确认撤除远端遮罩，下次空闲冻结后再显示。"),
        _ => ("等待空闲", "此会话空闲并确认画面冻结后显示遮罩。")
    };

    private bool MaskCanShow(RemoteMaskOperation operation, NativeTabPresentationStatus? picture) =>
        !RdpLiveDemand.HasViewers(operation.Target.Account.Id, operation.Target.Login.Id) &&
        ReadNativeRemoteMaskView(operation.Target.Row)?.CaptureInUse != true &&
        (operation.PauseMode is { } mode
            ? operation.Target.Account.RdpBackend == RdpClientBackend.SoulLink &&
                ReadRemoteMaskStyle(operation.Target.Account,mode,UseFrontendMask(mode,picture)) != null &&
                picture is { } state && state.Requested == mode &&
                state.Freeze is NativeTabFreezeState.Retained or NativeTabFreezeState.AwaitingMaskFrame
            : RdpRemoteMaskSession.SupportsManualSwitch(operation.Target.Account.RdpBackend));

    private static void SetAutoMaskInputGuard(RemoteMaskOperation operation, NativeTabLiveView? view)
    {
        if (!ReferenceEquals(operation.BlockedView, view))
        {
            operation.BlockedView?.TrackRemoteMaskFrame(operation, false, null);
            operation.BlockedView?.SetRemoteMaskInputBlocked(operation, false);
            operation.BlockedView = view;
        }
        view?.SetRemoteMaskInputBlocked(operation, true);
    }

    private async Task RefreshAfterMaskRemovalAsync(RemoteMaskOperation operation, Task<bool> removal)
    {
        await Task.Yield();
        // The lease observes/logs faults and validates the receipt even if renewal failed.
        await ((Task)removal).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext |
            ConfigureAwaitOptions.SuppressThrowing);
        if (_remoteMasks.TryGetValue(operation.Target.Row, out var current) && ReferenceEquals(current, operation) &&
            ReferenceEquals(operation.ObservedRemoval, removal))
            RefreshRemoteViewportMask();
    }

    private void RefreshRemoteMaskToolbar()
    {
        var selected = _viewing;
        bool selectedUsesInfoBar = false;
        foreach (var (button, binding) in _remoteMaskTileButtons.ToArray())
        {
            bool inUse = UsesTileMaskButton(binding.UsesInfoBar);
            selectedUsesInfoBar |= inUse && ReferenceEquals(selected, binding.Row);
            if (inUse)
                UpdateRemoteMaskButton(button, binding.Row, ReadRemoteMaskControlState(binding.Row), tile: true);
            else
                button.Visibility = Visibility.Collapsed;
        }

        if (selected == null)
        {
            BtnRemoteViewportMask.Visibility = BtnFullScreenRemoteViewportMask.Visibility = Visibility.Collapsed;
            return;
        }

        var state = ReadRemoteMaskControlState(selected);
        if (selectedUsesInfoBar) BtnRemoteViewportMask.Visibility = Visibility.Collapsed;
        else UpdateRemoteMaskButton(BtnRemoteViewportMask, selected, state);
        UpdateRemoteMaskButton(BtnFullScreenRemoteViewportMask, selected, state);
    }

    private void UpdateRemoteMaskButton(Button button, UserRow row, RemoteMaskControlState state, bool tile = false)
    {
        string label = state.FrontendPause ? $"前台停止 · {state.Summary}" : state.Automatic ? (state.Requested ? "自动遮罩开" : "自动遮罩关") : state.Status switch
        {
            MaskStatus.Waiting => "正在开启远端遮罩…",
            MaskStatus.Removing => "正在关闭远端遮罩…",
            MaskStatus.Unavailable => "远端遮罩" + state.Summary,
            _ => state.Requested ? "关闭远端遮罩" : "开启远端遮罩"
        };
        if (state.Automatic && state.Summary.Length > 0) label += " · " + state.Summary;
        string detail = MaskStatusText(state);
        if (state.Automatic && state.Enabled)
            detail += state.Requested ? " 点击关闭自动遮罩。" : " 点击开启自动遮罩。";
        if (tile) detail = $"{row.Account.Caption} · {detail}";
        button.Visibility = state.HasAction && (state.FrontendPause || state.Automatic || RdpRemoteMaskSession.SupportsManualSwitch(row.Account.RdpBackend))
            ? Visibility.Visible : Visibility.Collapsed;
        button.IsEnabled = state.Enabled;
        button.Content = (state.Automatic || state.FrontendPause) ? state.Summary switch
        {
            _ when !state.Requested => "遮罩已关",
            "远端已撤除" => "遮罩已撤除",
            "等待空闲" or "等待冻结" => "遮罩待命",
            "等待显示" or "等待遮罩帧" => "等待遮罩",
            "等待撤除" => "正在撤罩",
            "" => "自动遮罩",
            _ => state.Summary
        } : label;
        button.ToolTip = detail;
        AutomationProperties.SetName(button, $"{row.Account.Caption} · {label}");
        AutomationProperties.SetHelpText(button, detail);
    }

    private Task CloseRemoteViewportMaskAsync()
    {
        _remoteMaskTick?.Dispose();
        _remoteMaskTick = null;
        var retiring = _remoteMasks.Values.ToArray();
        _remoteMasks.Clear();
        _remoteMaskReceipts.Clear();
        return retiring.Length == 0 ? _remoteMaskRetirements.Completion
            : _remoteMaskRetirements.Track(retiring.Select(FinishMaskClosureAsync));
    }

    private static async Task FinishMaskClosureAsync(RemoteMaskOperation operation)
    {
        try
        {
            if (await operation.Lease.StopAsync()) SetAutoMaskInputGuard(operation, null);
        }
        catch (Exception ex)
        {
            ApplicationLog.Write("RDP", $"远端遮罩撤除失败 · 会话 {operation.Target.Login.Id} · {ex.GetType().Name}",
                operation.Target.Account.UserName);
        }
    }
}
