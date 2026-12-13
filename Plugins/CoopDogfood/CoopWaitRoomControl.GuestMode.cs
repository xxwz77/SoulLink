using System;
using System.IO;
using System.Linq;
using System.Windows.Controls;
using SoulLink.Plugins.CoopDogfood;

namespace SoulLink.Views;

internal sealed partial class CoopWaitRoomControl
{
    private enum GuestRoleMode { None, BetterGi, Independent }
    private sealed record GuestModeChoice(GuestRoleMode Mode, string Label);

    private static readonly GuestModeChoice BetterGiGuest = new(GuestRoleMode.BetterGi, "BGI");
    private static readonly GuestModeChoice IndependentGuest = new(GuestRoleMode.Independent, "轻量化BGI执行器");
    private static readonly GuestModeChoice[] MainGuestModes =
        [new(GuestRoleMode.None, "不兼任小号"), BetterGiGuest, IndependentGuest];
    private static readonly GuestModeChoice[] AlternateGuestModes = [BetterGiGuest, IndependentGuest];

    private readonly ComboBox _roleGuestMode = new() { MinWidth = 165, DisplayMemberPath = nameof(GuestModeChoice.Label) };
    private GuestRoleMode _mainGuestDraft;
    private GuestRoleMode _alternateGuestDraft = GuestRoleMode.BetterGi;
    private string? _mainGroupDraft;
    private string? _soloGroupDraft;
    private string? _alternateGroupDraft;
    private string? _standbyGroupDraft;
    private bool _loadingGuestMode;

    private GuestRoleMode RoleGuestMode => IsMainRole ? _mainGuestDraft : _alternateGuestDraft;
    private bool IndependentRoleGuest => RoleGuestMode == GuestRoleMode.Independent;

    private void SelectEditorRole(int index)
    {
        bool loading = _loadingEditorAccounts;
        _loadingEditorAccounts = true;
        try { _role.SelectedIndex = index; }
        finally { _loadingEditorAccounts = loading; }
    }

    private void LoadGuestModeDraft(string? accountId, CoopRoleSettings? saved)
    {
        bool previousIndependent = accountId != null && _launchSettings.IndependentGuest(accountId);
        _alternateGuestDraft = previousIndependent || saved is { Main: false, GroupName: CoopRideRules.IndependentGuestGroup }
            ? GuestRoleMode.Independent : GuestRoleMode.BetterGi;
        _mainGuestDraft = saved is { Main: true, StandbyGroupName.Length: > 0 }
            ? saved.StandbyGroupName == CoopRideRules.IndependentGuestGroup || previousIndependent
                ? GuestRoleMode.Independent : GuestRoleMode.BetterGi
            : GuestRoleMode.None;
        _mainGroupDraft = saved is { Main: true } ? BgiGroup(saved.GroupName) : null;
        _soloGroupDraft = saved is { Main: true } ? BgiGroup(saved.SoloGroupName) : null;
        _alternateGroupDraft = saved is { Main: false } ? BgiGroup(saved.GroupName) : null;
        _standbyGroupDraft = saved is { Main: true } ? BgiGroup(saved.StandbyGroupName) : null;

        static string? BgiGroup(string name) => name is "" or CoopRideRules.IndependentGuestGroup ? null : name;
    }

    private bool IsGuestTestRunningFor(string accountId) =>
        _routePanels.TryGetValue((accountId, true), out var panel) && panel.Busy;

    private void RefreshGuestModeEditor()
    {
        _loadingGuestMode = true;
        try
        {
            var choices = IsMainRole ? MainGuestModes : AlternateGuestModes;
            if (!ReferenceEquals(_roleGuestMode.ItemsSource, choices)) _roleGuestMode.ItemsSource = choices;
            _roleGuestMode.SelectedItem = choices.Single(choice => choice.Mode == RoleGuestMode);
        }
        finally { _loadingGuestMode = false; }
        _roleGuestMode.IsEnabled = _role.IsEnabled && _account.SelectedValue is string id && !IsGuestTestRunningFor(id);
    }

    private void ChangeGuestMode()
    {
        if (_loadingGuestMode || _roleGuestMode.SelectedItem is not GuestModeChoice choice) return;
        if (IsMainRole)
        {
            if (_mainGuestDraft == GuestRoleMode.BetterGi) _standbyGroupDraft = _standbyGroup.SelectedItem as string;
            _mainGuestDraft = choice.Mode;
            RefreshGroups(_group.SelectedItem as string, _soloGroup.SelectedItem as string, _standbyGroupDraft);
        }
        else
        {
            if (_alternateGuestDraft == GuestRoleMode.BetterGi) _alternateGroupDraft = _group.SelectedItem as string;
            _alternateGuestDraft = choice.Mode;
            RefreshGroups(_alternateGroupDraft);
        }
    }

    private void PrepareGuestModeSave(string accountId, bool independent)
    {
        if (IsGuestTestRunningFor(accountId))
            throw new InvalidOperationException("当前会话的小号占位调试正在运行，请等待结束后再保存角色设置。");
        if (!independent) return;
        if (!CoopRideRules.IndependentGuestEngineAvailable)
            throw new InvalidOperationException("请启用支持独立发车的轻量化BGI执行器，再保存此角色的占位方式。");
        CoopRideRules.EnsureIndependentGuestConfig(accountId);
        GameLocationPicker.ImportBoundGamePath(accountId);
    }

    private void CommitGuestMode(string accountId, bool independent)
    {
        if (_launchSettings.IndependentGuest(accountId) == independent) return;
        try { _launchSettings.SaveIndependentGuest(accountId, independent); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new IOException("角色资料已保存，暂时无法保存占位方式。请重新打开该角色后保存。", error);
        }
    }
}
