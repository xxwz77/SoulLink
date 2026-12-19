using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using SoulLink.CoopDogfood.Native;
using SoulLink.Models;
using SoulLink.Plugins.CoopDogfood;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed partial class CoopWaitRoomControl : UserControl
{
    private sealed record ImportContext(string AccountId, CoopSelection? Editing, int Revision, string Origin);
    private sealed record ImportOption(CoopMojanRoleCandidate Candidate)
    {
        public string Label => $"{Candidate.Name} · {Candidate.Uid}";
    }
    private sealed record ImportedDraft(string AccountId, string Name, string Uid, byte[]? Image, bool NewRole,
        int PreviousRoleIndex, int? ImportedRoleIndex);

    private readonly Func<ICoopWaitRoomAccess?> _getAccess;
    private readonly TextBox _nickname = new() { Width = 150, MaxLength = 40 };
    private readonly TextBox _uid = new() { Width = 140, MaxLength = 10 };
    private readonly ComboBox _role = new() { ItemsSource = new[] { "大号", "小号" }, SelectedIndex = 0 };
    private readonly TextBlock _roleTypeHint = Text("", "TextSecondary");
    private readonly Button _offlineEditedRole = new() { Content = "下线此角色", Visibility = Visibility.Collapsed };
    private readonly ComboBox _account = new() { MinWidth=130,DisplayMemberPath="UserName",SelectedValuePath="Id" };
    private readonly ComboBox _group = new() { MinWidth = 155 };
    private readonly Label _groupLabel;
    private readonly ComboBox _soloGroup = new() { MinWidth = 155 };
    private readonly Label _soloGroupLabel;
    private readonly ComboBox _standbyGroup = new() { MinWidth = 155 };
    private readonly Label _standbyGroupLabel;
    private sealed class OptionalGroup { public override string ToString() => "不使用"; }
    private static readonly OptionalGroup NoGroup = new();
    private readonly Image _imagePreview = new() { MaxWidth = 210, MaxHeight = 44, Margin = new(4), Visibility = Visibility.Collapsed };
    private readonly Button _pickImage = new() { Content = "添加昵称截图" };
    private readonly Button _importMojan = new() { Content = "从莫酱导入", IsEnabled = false };
    private readonly Button _openImages = new() { Content = "打开图片文件夹" };
    private readonly WrapPanel _importChoices = new() { Visibility = Visibility.Collapsed };
    private readonly ComboBox _importCandidates = new() { MinWidth = 180, DisplayMemberPath = nameof(ImportOption.Label) };
    private readonly Button _useCandidate = new() { Content = "填入所选角色", IsEnabled = false };
    private readonly Expander _roleEditor = new() { Header = "添加我的角色", IsExpanded = true };
    private readonly Button _depart = new() {Content="发车"};
    private readonly Button _online = new() {Content="手动上线"};
    private readonly Button _offline = new() {Content="手动下线"};
    private readonly Button _offlineAll = new() { Content = "全部下线", IsEnabled = false };
    private readonly Button _refresh = new() {Content="刷新列表"};
    private readonly Button _add = new() {Content="添加角色"};
    private readonly Button _edit = new() { Content = "编辑", Padding = new Thickness(9, 3, 9, 3) };
    private readonly Button _cancelEdit = new() { Content = "取消编辑", Visibility = Visibility.Collapsed };
    private readonly Button _generate = new() { Content = "生成配置组", IsEnabled = false };
    private readonly RoomCardPanel _roomCards = new();
    private readonly TextBlock _membersStatus = Text("", "TextSecondary");
    private readonly TextBlock _status = new() {TextWrapping=TextWrapping.Wrap};
    private readonly SoulLink.Plugins.CoopDogfood.CoopMainOnlineSettingsControl _schedule = new();
    private CancellationTokenSource? _activity;
    private IDisposable? _ticker;
    private Task _pending = Task.CompletedTask;
    private CoopOnlineMember[] _latest = [];
    private string _loadedOrigin = "";
    private bool _rosterKnown;
    private CoopSelection? _editing;
    private (string Name, string Uid)? _editedIdentity;
    private byte[]? _nameImage;
    private bool _nameImageChanged;
    private bool _loadingEditorAccounts;
    private string? _editorAccountId;
    private int _importRevision;
    private ImportContext? _candidateContext;
    private ImportedDraft? _importedDraft;
    private bool IsMainRole => _role.SelectedIndex == 0;

    private readonly CoopLaunchSettings _launchSettings;
    private readonly CoopManualHostTaskControl _manualHostTask;
    private readonly CoopMainRoleWindowControl _mainRoleWindow;
    private readonly CoopRoomSettingsControl _roomSettings;
    private readonly CoopRoomSettingsApi _roomSettingsApi;

    internal CoopWaitRoomControl(Func<ICoopWaitRoomAccess?> getAccess, CoopLaunchSettings launchSettings,
        CoopManualHostTasks manualHostTasks, CoopRoomSettingsApi roomSettings)
    {
        _getAccess=getAccess;
        _launchSettings = launchSettings;
        _alternateSchedule = new(launchSettings);
        _manualHostTask = new CoopManualHostTaskControl(manualHostTasks);
        _mainRoleWindow = new CoopMainRoleWindowControl(launchSettings);
        _mainRoleWindow.Saved += Render;
        _roomSettingsApi = roomSettings;
        _roomSettings = new CoopRoomSettingsControl(roomSettings);
        var editor = new StackPanel();
        WrapPanel FormRow()
        {
            var row = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
            editor.Children.Add(row);
            return row;
        }
        var identity = FormRow();
        Field(identity,"昵称",_nickname);
        Field(identity,"游戏 UID",_uid);
        _pickImage.ToolTip = "上传游戏中本人昵称区域的截图，供同车大号核对队友。";
        _importMojan.ToolTip = "选择莫酱文件夹，导入昵称、UID 和昵称截图。";
        AutomationProperties.SetName(_imagePreview, "游戏昵称截图预览");
        var images = FormRow();
        images.Children.Add(_pickImage);
        images.Children.Add(_importMojan);
        images.Children.Add(_openImages);
        images.Children.Add(_imagePreview);
        Field(_importChoices, "莫酱角色", _importCandidates);
        _importChoices.Children.Add(_useCandidate);
        editor.Children.Add(_importChoices);
        var binding = FormRow();
        Field(binding,"角色类型",_role);
        Field(binding,"本机会话",_account);
        binding.Children.Add(_offlineEditedRole);
        editor.Children.Add(_roleTypeHint);
        Field(FormRow(), "小号占位方式", _roleGuestMode);
        var groups = FormRow();
        _soloGroupLabel = Field(groups, "单人狗粮批发配置组（可选）", _soloGroup);
        _groupLabel = Field(groups, "联机发车配置组", _group);
        _standbyGroupLabel = Field(groups, "小号占位配置组", _standbyGroup);
        var commands = FormRow();
        commands.Children.Add(_generate);
        commands.Children.Add(_add);
        commands.Children.Add(_cancelEdit);
        _roleEditor.Content = editor;
        var actions = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        foreach (Button button in new[] {_online,_offline,_offlineAll,_depart,_refresh}) actions.Children.Add(button);
        foreach (Button button in new[] {_online,_offline,_offlineAll,_depart,_refresh,_add,_edit,_cancelEdit,_generate,_pickImage,_importMojan,_openImages,_useCandidate,_offlineEditedRole})
        {
            button.SetResourceReference(StyleProperty,"GhostButton");
            button.Margin=new Thickness(4);
        }
        _soloGroup.SetResourceReference(ForegroundProperty, "TextPrimary");
        const string offlineAllHint = "下线当前 SoulLink 账号的全部在线角色。";
        _offlineAll.ToolTip = offlineAllHint;
        AutomationProperties.SetHelpText(_offlineAll, offlineAllHint);
        ToolTipService.SetShowOnDisabled(_online, true);
        UpdateRoleFields();
        Content = BuildWorkspace(actions);
        _account.SelectionChanged += (_, _) => { if (!_loadingEditorAccounts) OnEditorAccountChanged(); };
        _role.SelectionChanged += (_, _) => { if (!_loadingEditorAccounts) ChangeRoleSelection(); };
        _roleGuestMode.SelectionChanged += (_, _) => ChangeGuestMode();
        _offlineEditedRole.Click += (_, _) => OfflineEditedRole();
        _pickImage.Click += (_, _) => PickRoleImage();
        _importMojan.Click += (_, _) => ImportMojan();
        _openImages.Click += (_, _) => OpenRoleImageDirectory();
        _importCandidates.SelectionChanged += (_, _) => _useCandidate.IsEnabled = _importCandidates.SelectedItem != null;
        _useCandidate.Click += (_, _) => UseSelectedMojanRole();
        _refresh.Click += (_, _) => { _roomSettings.Refresh(force: true); Run(null); };
        _online.Click+=(_,_)=>Run(true);
        _offline.Click+=(_,_)=>Run(false);
        _offlineAll.Click += (_, _) => RunOwnedOffline();
        _depart.Click+=(_,_)=>Run(null,depart:true);
        _add.Click += (_, _) => SaveRole();
        _edit.Click += (_, _) => BeginEdit();
        _cancelEdit.Click += (_, _) => FinishEdit();
        _generate.Click += (_, _) => GenerateGroups();
        Unloaded+=(_,_)=>SetActive(false);
    }

    private static Label Field(Panel row,string name,Control editor)
    {
        if (editor is ComboBox) editor.MaxWidth = 250;
        var label=new Label {Content=name, Target=editor,VerticalAlignment=VerticalAlignment.Center};
        label.SetResourceReference(ForegroundProperty,"TextPrimary");
        AutomationProperties.SetLabeledBy(editor, label);
        var pair = new StackPanel { Margin = new Thickness(0, 0, 10, 6) };
        pair.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(Visibility)) { Source = editor });
        pair.Children.Add(label);
        pair.Children.Add(editor);
        row.Children.Add(pair);
        return label;
    }

    private void UpdateRoleFields()
    {
        _groupLabel.Content = IsMainRole ? "联机发车配置组" : "小号占位配置组";
        _group.Visibility = _groupLabel.Visibility = IsMainRole || !IndependentRoleGuest ? Visibility.Visible : Visibility.Collapsed;
        _soloGroup.Visibility = _soloGroupLabel.Visibility = IsMainRole ? Visibility.Visible : Visibility.Collapsed;
        _standbyGroup.Visibility = _standbyGroupLabel.Visibility = IsMainRole && RoleGuestMode == GuestRoleMode.BetterGi
            ? Visibility.Visible : Visibility.Collapsed;
        _generate.Visibility = _group.Visibility;
        RefreshGuestModeEditor();
    }

    private void ChangeRoleSelection()
    {
        if (IsMainRole)
        {
            if (_alternateGuestDraft == GuestRoleMode.BetterGi) _alternateGroupDraft = _group.SelectedItem as string;
            RefreshGroups(_mainGroupDraft, _soloGroupDraft, _standbyGroupDraft);
        }
        else
        {
            _mainGroupDraft = _group.SelectedItem as string;
            _soloGroupDraft = _soloGroup.SelectedItem as string;
            if (_mainGuestDraft == GuestRoleMode.BetterGi) _standbyGroupDraft = _standbyGroup.SelectedItem as string;
            RefreshGroups(_alternateGroupDraft);
        }
        UpdateRoleTypeEditor();
    }

    private void UpdateRoleTypeEditor()
    {
        var access = _editing.HasValue ? _getAccess() as CoopPresenceAccess : null;
        var saved = _editing is { } selection ? access?.ReadRoleSettings(selection) : null;
        bool needsOffline = _editing is { } editing && saved != null && access?.IsRoleOffline(editing) != true;
        _nickname.IsEnabled = _uid.IsEnabled = _role.IsEnabled = !_editing.HasValue || saved != null && !needsOffline;
        RefreshGuestModeEditor();
        _offlineEditedRole.Visibility = needsOffline ? Visibility.Visible : Visibility.Collapsed;
        _offlineEditedRole.IsEnabled = !_roomRefreshing;
        _roleTypeHint.Text = needsOffline ? "确认下线后可以修改昵称、游戏 UID 和角色类型。"
            : _editing.HasValue && saved == null ? "角色绑定已变化，请重新打开编辑。"
            : saved != null && saved.Main != IsMainRole ? "切换类型后，可为该角色重新生成排程。" : "";
        _roleTypeHint.Visibility = _roleTypeHint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OfflineEditedRole()
    {
        if (_editing is not { } editing || IsBusy) return;
        var selected = _sessionRoles.FirstOrDefault(item => item.Selection.Seat == editing.Seat &&
            item.Selection.EntitlementGeneration == editing.EntitlementGeneration);
        if (selected == null) return;
        Run(false, target: selected.Selection);
    }

    private void PickRoleImage()
    {
        var picker = new OpenFileDialog { Title = "选择游戏昵称截图", Filter = "图片 (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp" };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            SetRoleImage(CoopRoleImage.ReadFile(picker.FileName), changed: true);
            _status.Text = "";
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            _status.Text = error is ArgumentException ? error.Message : "无法打开所选截图，请重新选择。";
        }
    }

    private void SetRoleImage(byte[]? image, bool changed = false)
    {
        _imagePreview.Source = CoopRoleImage.Preview(image);
        bool valid = _imagePreview.Source != null;
        _nameImage = valid ? image : null;
        _nameImageChanged = valid && changed;
        _imagePreview.Visibility = valid ? Visibility.Visible : Visibility.Collapsed;
        _pickImage.Content = valid ? "更换昵称截图" : "添加昵称截图";
    }

    private void OpenRoleImageDirectory()
    {
        if (_getAccess() is not CoopPresenceAccess access) return;
        try
        {
            string directory = access.EnsureRoleImageDirectory();
            using var launch = Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            _status.Text = "无法打开昵称图片文件夹。";
        }
    }

    private void ImportMojan()
    {
        if (_activity is not { } activity || IsBusy || _getAccess() is not CoopPresenceAccess access ||
            _account.SelectedValue is not string accountId) return;
        var current = new ImportContext(accountId, _editing, _importRevision, CoopPresenceAccess.Origin);
        var picker = new OpenFolderDialog
        {
            Title = "选择莫酱文件夹",
            Multiselect = false,
            ClientGuid = new Guid("75c98934-cd09-4c92-aa51-77410ffc551c")
        };
        if (picker.ShowDialog(Window.GetWindow(this)) != true || !ReferenceEquals(_activity, activity) ||
            !IsCurrent(current) || IsBusy || _getAccess() != access) return;
        InvalidateImportChoices();
        _pending = ImportMojanAsync(access, current with { Revision = _importRevision }, picker.FolderName, activity.Token);
    }

    private async Task ImportMojanAsync(CoopPresenceAccess access, ImportContext source, string folder, CancellationToken ct)
    {
        _roleEditor.IsEnabled = false;
        _edit.IsEnabled = false;
        _status.Text = "正在读取所选文件夹…";
        Control? nextFocus = null;
        try
        {
            var candidates = await CoopMojanRoleImport.ReadSelectedFolderAsync(source.AccountId, folder, ct);
            if (ct.IsCancellationRequested || !IsCurrent(source) || _getAccess() != access) return;
            if (candidates.Length == 0)
            {
                _status.Text = "所选文件夹中没有找到可导入的角色，请核对莫酱目录。";
                return;
            }
            if (source.Editing is { } editing && access.ReadRoleSettings(editing) is { } saved)
            {
                candidates = candidates.Where(candidate => candidate.Uid == saved.Uid).ToArray();
                if (candidates.Length == 0)
                {
                    _status.Text = "莫酱角色的 UID 与正在编辑的角色不同。请核对会话，或取消编辑后添加其他角色。";
                    return;
                }
            }
            if (candidates.Length == 1)
                nextFocus = ApplyMojanRole(access, source, candidates[0]);
            else
            {
                _candidateContext = source;
                _importCandidates.ItemsSource = candidates.Select(candidate => new ImportOption(candidate)).ToArray();
                _importChoices.Visibility = Visibility.Visible;
                _status.Text = "请选择要填入的莫酱角色。";
                nextFocus = _importCandidates;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (IsCurrent(source)) _status.Text = "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            if (IsCurrent(source)) _status.Text = "无法读取所选文件夹，请检查目录和读取权限。";
        }
        finally
        {
            _roleEditor.IsEnabled = true;
            if (!ct.IsCancellationRequested)
            {
                Render();
                (nextFocus ?? (IsCurrent(source) ? _importMojan : null))?.Focus();
            }
        }
    }

    private void UseSelectedMojanRole()
    {
        if (IsBusy || _getAccess() is not CoopPresenceAccess access || _candidateContext is not { } source ||
            !IsCurrent(source) || _importCandidates.SelectedItem is not ImportOption option) return;
        InvalidateImportChoices();
        ApplyMojanRole(access, source, option.Candidate)?.Focus();
    }

    private Control? ApplyMojanRole(CoopPresenceAccess access, ImportContext source, CoopMojanRoleCandidate candidate)
    {
        var existing = _editing == null ? CoopRoleBinding.Find(access, candidate.Uid) : null;
        if (existing != null && !existing.CanRecover)
        {
            if (existing.Settings.LocalAccountId != source.AccountId)
            {
                _status.Text = "该 UID 已存在。请在原角色所在的会话中编辑并核对绑定。";
                return _importMojan;
            }
            SelectSession(source.AccountId);
            if (BoundRole?.Selection.Seat != existing.Seat.Selection.Seat)
            {
                _status.Text = "请先确认该会话的角色绑定，再导入资料。";
                return _importMojan;
            }
            OpenRoleEditor(access, existing.Seat, existing.Settings);
        }

        bool newRole = _editing == null;
        int previousRole = _importedDraft is { NewRole: true } previous && previous.ImportedRoleIndex == _role.SelectedIndex
            ? previous.PreviousRoleIndex : _role.SelectedIndex;
        int? importedRole = newRole && (candidate.Main ?? existing?.Settings.Main) is { } main ? main ? 0 : 1 : null;
        if (newRole)
        {
            _nickname.Text = candidate.Name;
            _uid.Text = candidate.Uid;
            if (importedRole is { } index) _role.SelectedIndex = index;
        }
        else if (_uid.Text != candidate.Uid)
        {
            _status.Text = "莫酱角色的 UID 与正在编辑的角色不同。";
            return _importMojan;
        }

        var importedImage = CoopRoleImage.Preview(candidate.NameImage) == null ? null : candidate.NameImage;
        bool replacesImage = importedImage != null && (_editing is not { } selected ||
            !importedImage.AsSpan().SequenceEqual(access.ReadRoleImage(selected)));
        if (importedImage != null || newRole) SetRoleImage(importedImage, changed: replacesImage);
        _importedDraft = new(source.AccountId, candidate.Name, candidate.Uid, importedImage, newRole, previousRole, importedRole);
        _status.Text = newRole && existing != null ? "已找到原角色。请核对会话和配置组，点击「添加角色」确认重新绑定。"
            : importedImage == null ? (newRole ? "已填入莫酱昵称和 UID，请核对后添加昵称截图。"
                : "莫酱角色未提供可用截图。请核对 UID 和当前预览。")
            : !newRole && _nickname.Text != candidate.Name
                ? $"已载入同一 UID 的截图。莫酱昵称为「{candidate.Name}」，请核对预览后保存。"
                : "已填入莫酱角色，请核对昵称、UID 和截图后保存。";
        if (replacesImage && _editing is { } editing && access.RoleImageDiffersFromActiveLease(editing, importedImage))
            _status.Text += "请先下线该角色，再保存新截图。";
        return _pickImage;
    }

    private bool IsCurrent(ImportContext source) => source.Revision == _importRevision && source.Editing == _editing &&
        source.Origin == CoopPresenceAccess.Origin &&
        _account.SelectedValue is string accountId && accountId == source.AccountId;

    private void InvalidateImportChoices()
    {
        _importRevision++;
        _candidateContext = null;
        _importCandidates.ItemsSource = null;
        _importChoices.Visibility = Visibility.Collapsed;
    }

    private void OnEditorAccountChanged(bool reload = false)
    {
        var accountId = _account.SelectedValue as string;
        _importMojan.IsEnabled = accountId != null;
        bool changed = accountId != _editorAccountId;
        if (changed)
        {
            _editorAccountId = accountId;
            InvalidateImportChoices();
            if (_importedDraft is { } draft && draft.AccountId != accountId)
            {
                _importedDraft = null;
                bool clearUid = draft.NewRole && _uid.Text == draft.Uid;
                if (draft.NewRole && _nickname.Text == draft.Name) _nickname.Clear();
                if (clearUid) _uid.Clear();
                if (draft.NewRole && draft.ImportedRoleIndex == _role.SelectedIndex) SelectEditorRole(draft.PreviousRoleIndex);
                if (clearUid || draft.Image != null && ReferenceEquals(_nameImage, draft.Image))
                    SetRoleImage(_editing is { } editing && _getAccess() is CoopPresenceAccess access ? access.ReadRoleImage(editing) : null);
                _status.Text = "已切换会话，请核对当前角色资料。";
            }
        }
        if (!changed && !reload) return;
        var saved = _editing is { } selection && _getAccess() is CoopPresenceAccess owner &&
            owner.ReadRoleSettings(selection) is { } stored && stored.LocalAccountId == accountId ? stored : null;
        LoadGuestModeDraft(accountId, saved);
        RefreshGroups(IsMainRole ? _mainGroupDraft : _alternateGroupDraft, _soloGroupDraft, _standbyGroupDraft);
    }
    internal bool IsBusy => !_pending.IsCompleted || !_schedule.Pending.IsCompleted || !_alternateSchedule.Pending.IsCompleted ||
        !_rideReportPending.IsCompleted || _roomSettings.IsSaving || _scheduleGamePicker.Choosing || _potGamePicker.Choosing ||
        _routePanels.Values.Any(panel => panel.Busy);
    internal async Task StopAsync()
    {
        SetActive(false);
        var panels = _routePanels.Values.ToArray();
        foreach (var panel in panels) panel.Cancel();
        // Drain all readers. A completed history query cannot own a seat or a schedule.
        var reads = Task.WhenAll([_readEvents, _readRides, .. _boardReads, .. panels.Select(panel => panel.RoomRead)]);
        var work = Task.WhenAll(_pending, _rideReportPending, _adminMenuWork, _schedule.Pending,
            _alternateSchedule.Pending, _roomSettings.Pending, Task.WhenAll(panels.Select(panel => panel.Pending)));
        try { await reads; }
        catch (OperationCanceledException) when (reads.IsCanceled) { }
        catch (Exception ex)
        {
            ApplicationLog.Write("app", $"feature=coop_presence phase=stop_reads error={ex.GetType().Name}");
        }
        await work;
    }
    internal void SetActive(bool active)
    {
        if (active == (_activity != null)) return;
        if (active)
        {
            _activity=new();
            DesktopPlugins.Changed += UpdatePotSection;
            foreach (var refresh in _refreshBoards) refresh();
            _ticker=TickHub.Register("coop.online.members",5,() =>
            {
                _roomSettings.Refresh();
                RefreshVisiblePotRooms();
                Run(null);
            });
            _roomSettings.SetActive(_activity.Token);
            LoadSessions();
            LoadMine(resetRoster: _loadedOrigin != CoopPresenceAccess.Origin);
            Run(null);
        }
        else
        {
            DesktopPlugins.Changed -= UpdatePotSection;
            _ticker?.Dispose();
            _ticker=null;
            _activity!.Cancel();
            _roomSettings.CloseManagedWindow();
            foreach (Border card in _roomCards.Children)
                foreach (ListBoxItem row in ((RoomRoster)card.Tag).Members.Items)
                    if (row.ContextMenu is { } menu) menu.IsOpen = false;
            _activity.Dispose();
            _activity=null;
        }
        UpdatePotSection();
        UpdateScheduleSubscription();
        UpdateRideHistorySubscription();
    }
    private void LoadMine(bool resetRoster = false)
    {
        if (resetRoster)
        {
            _loadedOrigin = CoopPresenceAccess.Origin;
            _latest = [];
            _rosterKnown = false;
            _lastRoomSuccess = null;
            _roomFailure = null;
        }
        _sessionRoles = RolesForSession();
        var choices = BindingConflict ? _sessionRoles : [];
        if (_bindingChoice.ItemsSource is not CoopWaitRoomSeat[] previousOptions || !previousOptions.SequenceEqual(choices))
        {
            var previous = resetRoster ? null : (_bindingChoice.SelectedItem as CoopWaitRoomSeat)?.Selection;
            _bindingChoice.ItemsSource = choices;
            _bindingChoice.SelectedItem = choices.FirstOrDefault(item => item.Selection == previous);
        }
        Render();
    }
    private void LoadAccounts(string? preferred)
    {
        var accounts = CoopRideLaunch.LocalAccounts();
        if (_getAccess() is CoopPresenceAccess access)
        {
            var occupied = access.ConfiguredSeats().Where(seat => seat.Selection.Seat != _editing?.Seat)
                .Select(seat => access.ReadRoleSettings(seat.Selection)?.LocalAccountId).ToHashSet(StringComparer.Ordinal);
            accounts = accounts.Where(account => !occupied.Contains(account.Id)).ToArray();
        }
        _loadingEditorAccounts = true;
        try
        {
            _account.ItemsSource = accounts;
            _account.SelectedItem = accounts.FirstOrDefault(account => account.Id == preferred) ??
                (preferred == null && accounts.Length == 1 ? accounts[0] : null);
        }
        finally { _loadingEditorAccounts = false; }
        OnEditorAccountChanged(reload: true);
    }

    private void RefreshGroups(string? preferred = null, string? preferredSolo = null, string? preferredStandby = null)
    {
        UpdateRoleFields();
        bool usesBgiGroups = IsMainRole || !IndependentRoleGuest;
        string[] groups = usesBgiGroups && _account.SelectedItem is Account account ? CoopRideLaunch.ConfigGroups(account) : [];
        _group.ItemsSource = groups;
        object[] optional = [NoGroup, ..groups];
        _soloGroup.ItemsSource = optional;
        _standbyGroup.ItemsSource = groups;
        string roleGroup = IsMainRole ? CoopGroupTemplates.MainName : CoopGroupTemplates.AlternateName;
        string opposite = IsMainRole ? CoopGroupTemplates.AlternateName : CoopGroupTemplates.MainName;
        _group.SelectedItem = preferred == null
            ? MatchGroup(roleGroup) ?? MatchGroup("联机狗粮") ?? (groups.Length == 1 &&
                !string.Equals(groups[0], CoopGroupTemplates.SoloName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(groups[0], opposite, StringComparison.OrdinalIgnoreCase) ? groups[0] : null)
            : MatchGroup(preferred);
        _soloGroup.SelectedItem = (object?)MatchGroup(preferredSolo ?? "") ?? NoGroup;
        _standbyGroup.SelectedItem = MatchGroup(preferredStandby ?? CoopGroupTemplates.AlternateName);
        _group.IsEnabled = _soloGroup.IsEnabled = _standbyGroup.IsEnabled = groups.Length > 0;
        _generate.IsEnabled = usesBgiGroups && _account.SelectedItem is Account;
        _soloGroup.ToolTip = _group.ToolTip = _account.SelectedItem == null ? "请先选择本机会话。"
            : groups.Length == 0 ? "该会话的 BetterGI 目录里没有可选配置组。" : null;
        string? MatchGroup(string name) => groups.FirstOrDefault(group => string.Equals(group, name, StringComparison.OrdinalIgnoreCase));
    }

    private void GenerateGroups()
    {
        if (_activity is not { } activity || IsBusy || _account.SelectedItem is not Account account ||
            !IsMainRole && IndependentRoleGuest) return;
        bool main = IsMainRole;
        var templates = main ? CoopGroupTemplates.TemplateSet.All : CoopGroupTemplates.TemplateSet.AlternateOnly;
        string title = main ? "生成大号配置组" : "生成小号配置组";
        string names = main
            ? $"「{CoopGroupTemplates.SoloName}」、「{CoopGroupTemplates.MainName}」和「{CoopGroupTemplates.AlternateName}」"
            : $"「{CoopGroupTemplates.AlternateName}」";
        if (!ThemedMessage.Confirm(Window.GetWindow(this), title,
                $"将为「{account.UserName}」生成 {names}。若该会话的 BetterGI 正在运行，生成时会关闭它并中断当前任务，完成后重新打开原先运行的普通 BetterGI 进程。继续吗？") ||
            IsBusy || !ReferenceEquals(_activity, activity) || !ReferenceEquals(_account.SelectedItem, account) || IsMainRole != main ||
            !main && IndependentRoleGuest) return;
        _pending = GenerateGroupsAsync(account, templates, activity.Token);
    }

    private async Task GenerateGroupsAsync(Account account, CoopGroupTemplates.TemplateSet templates, CancellationToken ct)
    {
        bool alternateOnly = templates == CoopGroupTemplates.TemplateSet.AlternateOnly;
        string action = alternateOnly ? "生成小号配置组" : "生成大号配置组";
        _roleEditor.IsEnabled = false;
        _edit.IsEnabled = false;
        _status.Text = $"正在{action}…";
        try
        {
            var selected = _group.SelectedItem as string;
            var selectedSolo = _soloGroup.SelectedItem as string;
            var selectedStandby = _standbyGroup.SelectedItem as string;
            var paths = await CoopGroupTemplates.GenerateForAccountAsync(account.Id, templates, ct);
            if (ct.IsCancellationRequested) return;
            BgiDataCenter.Refresh(account.UserName);
            var names = paths.Select(Path.GetFileNameWithoutExtension).ToArray();
            var roleName = alternateOnly ? CoopGroupTemplates.AlternateName : CoopGroupTemplates.MainName;
            RefreshGroups(selected ?? names.FirstOrDefault(name => name == roleName), selectedSolo, selectedStandby);
            _status.Text = "配置组已就绪 · " + string.Join("、", names);
            CoopModuleActivity.Write(account.Id, null, action, "配置组已就绪");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            if (!ct.IsCancellationRequested)
            {
                _status.Text = error.Message;
                CoopModuleActivity.Write(account.Id, null, action, "失败", error.GetType().Name);
            }
        }
        finally
        {
            _roleEditor.IsEnabled = true;
            if (!ct.IsCancellationRequested) Render();
        }
    }

    private void BeginEdit()
    {
        if (IsBusy || _getAccess() is not CoopPresenceAccess access) return;
        if (CanAddRole)
        {
            _roleEditor.IsExpanded = true;
            _sections.SelectedIndex = RolesPage;
            _nickname.Focus();
            return;
        }
        if (BoundRole is not CoopWaitRoomSeat seat ||
            access.ReadRoleSettings(seat.Selection) is not { } saved) return;
        OpenRoleEditor(access, seat, saved);
        if (!_nickname.Focus()) _account.Focus();
    }

    private void OpenRoleEditor(CoopPresenceAccess access, CoopWaitRoomSeat seat, CoopRoleSettings saved)
    {
        InvalidateImportChoices();
        _importedDraft = null;
        _editing = seat.Selection;
        _editedIdentity = (saved.Name, saved.Uid);
        _roleEditor.Header = "编辑角色「" + saved.Name + "」";
        _roleEditor.IsExpanded = true;
        _nickname.Text = saved.Name;
        _uid.Text = saved.Uid;
        SelectEditorRole(saved.Main ? 0 : 1);
        LoadAccounts(saved.LocalAccountId);
        var image = access.ReadRoleImage(seat.Selection);
        SetRoleImage(image);
        _status.Text = access.RoleImageDiffersFromActiveLease(seat.Selection, image)
            ? "图片文件已更改或移除。再次上线时使用文件夹中的图片。" : "";
        _add.Content = "保存角色设置";
        _cancelEdit.Visibility = Visibility.Visible;
        _sections.SelectedIndex = RolesPage;
        UpdateRoleTypeEditor();
        RenderRoleHeader();
    }

    private void FinishEdit()
    {
        InvalidateImportChoices();
        _importedDraft = null;
        _editing = null;
        _editedIdentity = null;
        _roleEditor.Header = "添加我的角色";
        _nickname.IsEnabled = _uid.IsEnabled = _role.IsEnabled = true;
        _nickname.Clear();
        _uid.Clear();
        SetRoleImage(null);
        SelectEditorRole(0);
        LoadGuestModeDraft(_account.SelectedValue as string, null);
        RefreshGroups();
        _add.Content = "添加角色";
        _cancelEdit.Visibility = Visibility.Collapsed;
        _status.Text = "";
        UpdateRoleTypeEditor();
        RenderRoleHeader();
    }

    private void SaveRole()
    {
        if (_activity is not { } activity || IsBusy || _editing == null && !CanAddRole || _getAccess() is not CoopPresenceAccess access) return;
        _pending = SaveRoleAsync(access, activity.Token);
    }

    private async Task SaveRoleAsync(CoopPresenceAccess access, CancellationToken ct)
    {
        try
        {
            if (_account.SelectedItem is not Account account)
                throw new ArgumentException("请选择本机会话。");
            string accountId = account.Id;
            bool independent = IndependentRoleGuest;
            string groupName = !IsMainRole && independent ? CoopRideRules.IndependentGuestGroup :
                _group.SelectedItem as string ?? throw new ArgumentException(IsMainRole ? "请选择联机发车配置组。" : "请选择小号占位配置组。");
            if (_importedDraft is { Image: { } importedImage } draft && ReferenceEquals(importedImage, _nameImage) &&
                (draft.AccountId != accountId || draft.Uid != _uid.Text.Trim()))
                throw new ArgumentException("会话或 UID 已变更，请重新选择该角色的截图。");
            string soloGroupName = IsMainRole ? _soloGroup.SelectedItem as string ?? "" : "";
            string standbyGroupName = !IsMainRole || RoleGuestMode == GuestRoleMode.None ? "" : independent
                ? CoopRideRules.IndependentGuestGroup
                : _standbyGroup.SelectedItem as string ?? throw new ArgumentException("请选择小号占位配置组，或选择不兼任小号。");
            if (_editing is { } selection)
            {
                var saved = access.ReadRoleSettings(selection) ?? throw new InvalidOperationException("当前找不到这个角色。");
                if (_editedIdentity != (saved.Name, saved.Uid))
                    throw new InvalidOperationException("角色资料已变化，请重新打开编辑。");
                bool changedType = saved.Main != IsMainRole;
                bool main = IsMainRole;
                var entered = (Name: _nickname.Text.Trim(), Uid: _uid.Text.Trim());
                (string Name, string Uid)? identity = null;
                if (entered != (saved.Name, saved.Uid))
                {
                    if (!access.IsRoleOffline(selection)) throw new InvalidOperationException("请确认该角色已下线后，再修改昵称或 UID。");
                    identity = CoopPresenceAccess.NormalizeRoleIdentity(entered.Name, entered.Uid);
                }
                bool changedUid = identity is { } newIdentity && newIdentity.Uid != saved.Uid;
                _roleEditor.IsEnabled = false;
                _edit.IsEnabled = false;
                byte[]? replacement = _nameImageChanged && _nameImage is { } image &&
                    !image.AsSpan().SequenceEqual(access.ReadRoleImage(selection)) ? image : null;
                if (identity is { } confirmed && !ThemedMessage.Confirm(Window.GetWindow(this), "确认修改角色资料",
                    $"将「{saved.Name} · {saved.Uid}」修改为「{confirmed.Name} · {confirmed.Uid}」。请确认昵称截图仍对应这个游戏角色。" +
                    (changedUid ? "\n更换 UID 后，请重新配置此角色的狗粮排程。" : ""))) return;
                if (ct.IsCancellationRequested || _editing != selection || _getAccess() != access) return;
                if (access.ReadRoleSettings(selection) is not { } current || (current.Name, current.Uid) != (saved.Name, saved.Uid))
                    throw new InvalidOperationException("角色资料已变化，请重新打开编辑。");
                PrepareGuestModeSave(accountId, independent);
                await access.UpdateRoleSettingsAsync(selection, accountId, groupName, saved.Requeue, saved.Cutoff,
                    soloGroupName, ct, nameImage: replacement, standbyGroupName: standbyGroupName, mainRole: main, identity: identity);
                CommitGuestMode(accountId, independent);
                if (ct.IsCancellationRequested) return;
                FinishEdit();
                LoadSessions();
                SelectSession(accountId);
                LoadMine();
                _status.Text = changedUid ? "游戏 UID 已更新。请在「狗粮排程」重新配置此角色。"
                    : changedType ? "角色类型已更新。请在「狗粮排程」核对新角色的排程设置。" : "角色设置已保存。";
                CoopModuleActivity.Write(accountId, selection.Seat, "编辑角色", "设置已保存");
            }
            else if (CoopRoleBinding.Find(access, _uid.Text.Trim()) is { } existing)
            {
                if (!existing.CanRecover)
                    throw new InvalidOperationException("该 UID 已绑定现有会话，请在原会话中编辑角色。");
                if (!access.IsRoleOffline(existing.Seat.Selection))
                    throw new InvalidOperationException("请在「状态与联机控制」的在线名单中右键下线该角色，确认下线后再重新绑定。");

                var saved = existing.Settings;
                string name = string.IsNullOrWhiteSpace(_nickname.Text) ? saved.Name : _nickname.Text.Trim();
                var target = new CoopRoleSettings(name, saved.Uid, IsMainRole, accountId, groupName,
                    false, null, soloGroupName, standbyGroupName);
                var image = _nameImage;
                if (image == null && !access.HasRoleImage(existing.Seat.Selection))
                    throw new ArgumentException("原昵称截图缺失，请添加自己的游戏昵称截图。");
                _roleEditor.IsEnabled = false;
                _edit.IsEnabled = false;
                string groupSummary = !target.Main && independent ? "轻量化BGI执行器占位" : $"配置组「{groupName}」";
                if (target.Main && independent) groupSummary += " · 兼任独立小号";
                if (!ThemedMessage.Confirm(Window.GetWindow(this), "重新绑定联机角色",
                    $"「{existing.Seat.Label}」的原会话已移除或解绑。要绑定到「{account.UserName}」吗？\n" +
                    $"昵称「{target.Name}」 · {(target.Main ? "大号" : "小号")} · {groupSummary}\n" +
                    (image == null ? "沿用原昵称截图。" : "使用本次选择的昵称截图。") +
                    (saved.Main == target.Main ? "绑定后请核对狗粮排程。" : "角色类型将改变，需要重新配置狗粮排程。"))) return;
                if (ct.IsCancellationRequested || _getAccess() != access || _editing != null || !CanAddRole ||
                    !ReferenceEquals(_account.SelectedItem, account)) return;
                PrepareGuestModeSave(accountId, independent);
                await existing.RebindAsync(access, target, image, ct);
                CommitGuestMode(accountId, independent);
                if (ct.IsCancellationRequested) return;
                FinishEdit();
                LoadSessions();
                SelectSession(accountId);
                LoadMine();
                _status.Text = $"已将「{target.Name}」重新绑定到「{account.UserName}」。请在「狗粮排程」核对设置。";
                CoopModuleActivity.Write(accountId, existing.Seat.Selection.Seat, "重新绑定角色", "角色已保存");
            }
            else
            {
                if (_nameImage is not { } nameImage)
                    throw new ArgumentException("请添加自己的游戏昵称截图。");
                PrepareGuestModeSave(accountId, independent);
                var added = access.AddProfile(_nickname.Text, _uid.Text, IsMainRole, accountId, groupName,
                    requeue: false, cutoff: null, soloGroupName: soloGroupName, nameImage: nameImage, standbyGroupName: standbyGroupName);
                CommitGuestMode(accountId, independent);
                InvalidateImportChoices();
                _importedDraft = null;
                SelectSession(accountId);
                LoadMine();
                _nickname.Clear();
                _uid.Clear();
                SetRoleImage(null);
                _status.Text = "角色已添加。";
                CoopModuleActivity.Write(accountId, added.Selection.Seat, "添加角色", "角色已保存");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or
            System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
        { _status.Text = e is UnauthorizedAccessException ? "无法保存角色资料，请检查图片文件夹的访问权限。" : e.Message; }
        finally
        {
            _roleEditor.IsEnabled = true;
            if (!ct.IsCancellationRequested) Render();
        }
    }
    private void Render()
    {
        UpdateRoleTypeEditor();
        RenderRoleHeader();
        var seat = BoundRole?.Selection;
        var access = _getAccess() as CoopPresenceAccess;
        if (seat is { } current && access != null) seat = access.CurrentLeaseRole(current);
        bool ownOnline=seat is {} selected && _latest.Any(m=>m.Seat==selected.Seat);
        bool hasNameImage = seat is { } role && access?.HasRoleImage(role) == true;
        _online.IsEnabled = !_roomSettings.MaintenanceActive && _rosterKnown && !ownOnline && hasNameImage;
        _online.ToolTip = seat.HasValue && !hasNameImage ? "请在角色设置添加自己的游戏昵称截图。" : null;
        _offline.IsEnabled=_rosterKnown && ownOnline;
        _offlineAll.IsEnabled = _rosterKnown && !_roomRefreshing && _latest.Any(member => member.IsMine);
        _depart.IsEnabled=!_roomSettings.MaintenanceActive && _rosterKnown && ownOnline && seat?.Role==LocalRole.Main && _latest.Count(m=>m.Role=="alternate")>=3;
        RenderWorkspace(seat);
    }

    private sealed record RoomRoster(string? Key, TextBlock Heading, ListBox Members);

    private void RenderMemberList()
    {
        var online = _rosterKnown ? _latest : [];
        var localSeats = _sessionRoles.Select(item => item.Selection.Seat).ToHashSet();
        var groups = online.GroupBy(member => member.RoomId)
            .OrderBy(group => group.Key != null).ThenBy(group => group.First().DisplayRoom, StringComparer.CurrentCulture)
            .ThenBy(group => group.Key, StringComparer.Ordinal).ToArray();
        var roomKeys = groups.Select(group => group.Key).ToHashSet();
        var cards = _roomCards.Children.Cast<Border>().ToArray();
        foreach (var card in cards)
        {
            var roster = (RoomRoster)card.Tag;
            if (roomKeys.Contains(roster.Key)) continue;
            foreach (ListBoxItem row in roster.Members.Items)
                if (row.ContextMenu is { } menu) menu.IsOpen = false;
            _roomCards.Children.Remove(card);
        }
        for (int index = 0; index < groups.Length; index++)
        {
            var group = groups[index];
            var card = Array.Find(cards, item => ((RoomRoster)item.Tag).Key == group.Key) ?? CreateRoomCard(group.Key);
            var roster = (RoomRoster)card.Tag;
            string roomName = group.First().DisplayRoom;
            string heading = $"{roomName} · {group.Count()} 个在线角色";
            if (roster.Heading.Text != heading)
            {
                roster.Heading.Text = heading;
                AutomationProperties.SetName(roster.Members, roomName);
            }
            UpdateRoomMembers(roster.Members, group, localSeats);
            if (index < _roomCards.Children.Count && ReferenceEquals(_roomCards.Children[index], card)) continue;
            _roomCards.Children.Remove(card);
            _roomCards.Children.Insert(index, card);
        }
        _membersStatus.Text = _rosterKnown ? (online.Length == 0 ? "暂无角色在线。" : "")
            : _roomFailure ?? (_roomRefreshing ? "正在加载房间…" : "尚未刷新房间。");
        _membersStatus.Visibility = _membersStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateRoomMembers(ListBox list, IEnumerable<CoopOnlineMember> members, HashSet<Guid> localSeats)
    {
        var rows = list.Items.Cast<ListBoxItem>().ToArray();
        var keyed = rows.ToDictionary(row => ((CoopOnlineMember)row.Tag).Seat);
        var desired = members.OrderByDescending(member => member.IsMine).ThenBy(member => member.Label)
            .Select(MemberRow).ToArray();
        var required = desired.ToHashSet();
        var selected = list.SelectedItem;
        foreach (var row in rows.Where(row => !required.Contains(row)))
        {
            if (row.ContextMenu is { } menu) menu.IsOpen = false;
            list.Items.Remove(row);
        }
        for (int index = 0; index < desired.Length; index++)
        {
            var row = desired[index];
            if (index < list.Items.Count && ReferenceEquals(list.Items[index], row)) continue;
            list.Items.Remove(row);
            list.Items.Insert(index, row);
        }
        if (selected is ListBoxItem selectedRow && required.Contains(selectedRow)) list.SelectedItem = selectedRow;

        ListBoxItem MemberRow(CoopOnlineMember member)
        {
            if (!keyed.TryGetValue(member.Seat, out var row))
            {
                row = new ListBoxItem { Content = new TextBlock { TextWrapping = TextWrapping.Wrap } };
                row.SetResourceReference(StyleProperty, "NavItem");
            }
            bool wasMine = row.Tag is CoopOnlineMember { IsMine: true };
            row.Tag = member;
            string account = string.IsNullOrWhiteSpace(member.AccountName) ? "账号未提供" : member.AccountName;
            string role = member.Role == "main" ? "大号" : "小号";
            string ownership = localSeats.Contains(member.Seat) ? " · 本会话" : member.IsMine ? " · 我的角色" : "";
            string title = $"{account} · {member.Label} · {role}{ownership}";
            var label = (TextBlock)row.Content;
            if (label.Text != title || wasMine != member.IsMine)
            {
                label.Text = title;
                label.FontWeight = member.IsMine ? FontWeights.SemiBold : FontWeights.Normal;
                label.SetResourceReference(ForegroundProperty, member.IsMine ? "DesktopAccent" : "TextPrimary");
                AutomationProperties.SetName(row, title);
            }
            UpdateMemberMenu(row, member);
            return row;
        }
    }

    private void RunOwnedOffline(CoopOnlineMember? member = null)
    {
        if (_activity is not { } activity || IsBusy || !_rosterKnown || _loadedOrigin != CoopPresenceAccess.Origin ||
            _getAccess() is not CoopPresenceAccess access) return;
        var targets = _latest.Where(item => item.IsMine && (member == null || item.Seat == member.Seat)).ToArray();
        if (targets.Length == 0) return;
        _pending = RunAsync(access, activity.Token, null, false, targets, allOwned: member == null);
    }

    private static async Task<string> OfflineOwnedAsync(CoopPresenceAccess access, CoopOnlineMember[] targets, bool allOwned, CancellationToken ct)
    {
        int confirmed = 0;
        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (target, token) =>
        {
            try
            {
                if (await access.OfflineOwnedAsync(target, token).ConfigureAwait(false)) Interlocked.Increment(ref confirmed);
            }
            catch (Exception ex) when (!token.IsCancellationRequested && (ex is System.Net.Http.HttpRequestException or IOException or
                System.Text.Json.JsonException or OperationCanceledException or InvalidOperationException or UnauthorizedAccessException))
            {
                ApplicationLog.Write("app", $"feature=coop_presence phase=owned_offline seat={target.Seat:N} result=unconfirmed error={ex.GetType().Name}");
            }
        });
        int remaining = targets.Length - confirmed;
        ApplicationLog.Write("app", $"feature=coop_presence phase=owned_offline requested={targets.Length} confirmed={confirmed}");
        return allOwned ? $"已确认下线 {confirmed} 个角色。" + (remaining == 0 ? "" : $"另有 {remaining} 个结果待核对。")
            : remaining == 0 ? $"「{targets[0].Label}」已下线。" : $"「{targets[0].Label}」的下线结果待核对。";
    }
    private void Run(bool? online, bool depart = false, CoopSelection? target = null)
    {
        if (_activity is not {} activity || IsBusy || _getAccess() is not CoopPresenceAccess access) return;
        if (_loadedOrigin!=CoopPresenceAccess.Origin) LoadMine(resetRoster: true);
        _pending=RunAsync(access,activity.Token,online,depart, target: target);
    }
    private async Task RunAsync(CoopPresenceAccess access, CancellationToken ct, bool? online, bool depart,
        CoopOnlineMember[]? ownedTargets = null, bool allOwned = false, CoopSelection? target = null)
    {
        if (_loadedOrigin.Length==0) { Render(); return; }
        var chosen = target ?? BoundRole?.Selection;
        if ((online.HasValue || depart) && !chosen.HasValue) return;
        if ((online == true || depart) && _roomSettings.MaintenanceActive)
        {
            _roomSettings.Refresh(force: true);
            return;
        }
        if (online == true && chosen is { } join && access.ReadRoleImage(join) == null)
        {
            _status.Text = "角色的昵称图片缺失或无效，请在「角色与配置组」检查截图。";
            return;
        }
        _online.IsEnabled=_offline.IsEnabled=_offlineAll.IsEnabled=_depart.IsEnabled=_add.IsEnabled=false;
        var operation = ownedTargets != null ? (allOwned ? "全部下线" : "下线") : depart ? "发车" : online == true ? "上线" : online == false ? "下线" : null;
        var seat = chosen?.Seat;
        string? accountId = SelectedAccountId;
        _sessionTabs.IsEnabled = operation == null;
        _roomRefreshing = true;
        RenderService();
        RenderRoleHeader();
        var origin=_loadedOrigin;
        bool readingRoster = false;
        try
        {
            string message="";
            if (ownedTargets != null)
            {
                _status.Text = $"正在下线 {ownedTargets.Length} 个角色…";
                message = await OfflineOwnedAsync(access, ownedTargets, allOwned, ct);
            }
            if (depart && chosen is { } host)
                message=await access.ConfirmAssignmentAsync(host,ct)?"已取得本车名单。":"未确认发车，请刷新房间状态。";
            if (online.HasValue && chosen is { } s)
            {
                if (online.Value)
                {
                    if (access.RoleWindow(s)?.RoleAt(DateTime.Now) == LocalRole.Alternate &&
                        access.ReadRoleSettings(s) is { LocalAccountId: { Length: > 0 } id } &&
                        CoopSoloPrerequisite.WaitingReason(id, DateTime.Now) is { } wait)
                    {
                        _status.Text = wait;
                        return;
                    }
                    var result = await access.JoinOnlineAsync(s, Guid.NewGuid(), () => access.IsAuthorized(s), ct);
                    if (result == CoopWriteOutcome.Rejected) _roomSettings.Refresh(force: true);
                    bool standby = access.ReadRoleSettings(s)?.Main == true && access.CurrentLeaseRole(s).Role == LocalRole.Alternate;
                    message = (access.GetType().GetMethod("RoleKeyProblem", System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.NonPublic)?.Invoke(access, [s]) as string) ?? (result == CoopWriteOutcome.Confirmed ? standby ? "已上线，本次为占位角色。" : "已上线。"
                        : ReadHostModerationReason?.Invoke(access, s) == "frozen" ? "当前角色或账号的联机资格已冻结，解冻后可重新上线。"
                        : result switch
                        {
                            CoopWriteOutcome.Denied => RemoteLink.State.SignedIn ? "上线授权未通过，请核对 SoulLink 登录状态与联机狗粮权限。"
                                : "请登录 SoulLink 远程账号后再上线。",
                            CoopWriteOutcome.RoleMismatch => "房间确认的候车角色已变化，请刷新后重试。",
                            CoopWriteOutcome.Rejected => access.ExplainRejectedManualJoin(s),
                            _ => "上线结果待核对。已有未确认请求时，再次点击会先核对原请求。",
                        });
                }
                else if (!await access.OfflineAsync(s, ct)) message = "下线结果待核对。";
                else message = access.StoppedUntilNextStart(s) is { } start
                    ? $"已下线。本轮不再自动上线，下次 {start:HH:mm:ss} 恢复排程。"
                    : "已下线。";
            }
            if (operation != null && message.Length > 0)
            {
                _status.Text = message;
                if (ownedTargets == null) CoopModuleActivity.Write(accountId, seat, operation, message);
            }
            // The following read is retried by the room tick. It does not change
            // the outcome of a preceding join, departure or offline operation.
            readingRoster = true;
            var members=await access.MembersAsync(ct);
            if(ct.IsCancellationRequested || origin!=CoopPresenceAccess.Origin) return;
            _latest = members;
            _rosterKnown = true;
            _lastRoomSuccess = DateTimeOffset.Now;
            if (_roomFailure != null) CoopModuleActivity.Write(accountId, null, "房间列表", "刷新已恢复");
            _roomFailure = null;
        }
        catch(Exception) when(ct.IsCancellationRequested) {}
        catch(Exception e)
        {
            if (origin != CoopPresenceAccess.Origin) return;
            string reason = e switch
            {
                System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized } => "请登录 SoulLink 远程账号。",
                System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden } => "当前账号未获联机狗粮授权。",
                System.Net.Http.HttpRequestException { StatusCode: { } code } => $"请求被拒绝（HTTP {(int)code}）",
                System.Net.Http.HttpRequestException { HttpRequestError: System.Net.Http.HttpRequestError.NameResolutionError } => "无法解析联机服务器地址",
                System.Net.Http.HttpRequestException { HttpRequestError: System.Net.Http.HttpRequestError.ConnectionError } => "联机服务器连接中断",
                System.Net.Http.HttpRequestException => "联机服务器暂时无法连接或响应无法验证",
                OperationCanceledException => "联机服务器响应超时",
                InvalidDataException or System.Text.Json.JsonException => "联机服务器返回格式无效",
                _ => "未能完成联机请求"
            };
            if (readingRoster)
            {
                if (_roomFailure != reason) CoopModuleActivity.Write(accountId, null, "房间列表", "刷新未成功，将自动重试", reason);
                _roomFailure = reason;
            }
            else
            {
                _status.Text = $"{operation}结果待核对。{reason}";
                if (ownedTargets == null) CoopModuleActivity.Write(accountId, seat, operation ?? "联机操作", "结果待核对", reason);
            }
            _rosterKnown=false;
            _latest=[];
            string detail = e is System.Net.Http.HttpRequestException http ? $" kind={http.HttpRequestError} http={(int?)http.StatusCode}" : "";
            ApplicationLog.Write("app",$"feature=coop_presence phase={(readingRoster ? "roster" : "room_action")} result=unconfirmed error={e.GetType().Name}{detail}");
        }
        finally
        {
            _roomRefreshing = false;
            _sessionTabs.IsEnabled = true;
            _add.IsEnabled = true;
            if(!ct.IsCancellationRequested) Render();
        }
    }
}
