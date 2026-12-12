using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class RemoteAdminPage
{
    private const string LegacyRdpFramePolicy = "RDP-Tcp/DWMFRAMEINTERVAL";
    private sealed record RdpPolicyRow(RdpGroupPolicy.Setting Setting, Control Input, TextBlock? Preview = null);
    private sealed record RdpPolicyDraft(Dictionary<string, int?> Values, List<RdpPolicyRow> Changes, string? Error)
    {
        internal bool IsEdited => Changes.Count > 0 || Error != null;
    }

    private readonly List<RdpPolicyRow> _policyRows = [];
    private Dictionary<string, int?>? _policyOriginal;
    private bool _rdpOperationRunning, _policyReading, _policyPopulating, _canSyncRdpPolicy, _frameRateEdited;

    private async void RdpPolicyEditor_Expanded(object sender, RoutedEventArgs e)
    {
        if (e.Source == RdpPolicyEditor && ReadRdpPolicyDraft()?.IsEdited != true)
            await ReadRdpPolicyAsync();
    }

    private async void BtnReadRdpPolicy_Click(object sender, RoutedEventArgs e)
    {
        if (ReadRdpPolicyDraft()?.IsEdited == true && !Dialogs.Confirm(
            "重新读取本机策略会清除当前预览。", "重新读取远程桌面组策略")) return;
        await ReadRdpPolicyAsync();
    }

    private async Task ReadRdpPolicyAsync()
    {
        if (_policyReading) return;
        _policyReading = true;
        UpdateRdpPolicyEditor();
        SetPolicyFeedback(RdpPolicyStatusText, "正在读取本机远程桌面设置…");
        try
        {
            var current = await Task.Run(ReadRdpPolicySnapshot);
            _canSyncRdpPolicy = LocalUserService.IsElevated();
            PopulateRdpPolicy(current);
            SetPolicyFeedback(RdpPolicyStatusText, "");
        }
        catch (Exception ex)
        {
            ClearRdpPolicy();
            SetPolicyFeedback(RdpPolicyStatusText, $"读取本机远程桌面设置失败。{ex.GetBaseException().Message}", error: true);
        }
        finally
        {
            _policyReading = false;
            UpdateRdpPolicyEditor();
        }
    }

    private static Dictionary<string, int?> ReadRdpPolicySnapshot()
    {
        var current = RdpGroupPolicy.ReadCurrent();
        if (RdpGroupPolicy.Items.Any(setting => !current.ContainsKey(setting.Name)))
            throw new InvalidOperationException("当前值不完整，请重新读取。");
        return current;
    }

    private void ClearRdpPolicy()
    {
        _policyOriginal = null;
        _frameRateEdited = false;
        _policyRows.Clear();
        RdpPolicyRows.Children.Clear();
        RdpPolicyGroups.Children.Clear();
    }

    private static string PolicyGroup(string key) => key switch
    {
        "ImageQuality" or "GraphicsProfile" or "MaxCompressionLevel" or "AVC444ModePreferred"
            or RdpGroupPolicy.Frames or LegacyRdpFramePolicy => "画质与帧率",
        "bEnumerateHWBeforeSW" or "AVCHardwareEncodePreferred" or "fEnableWddmDriver"
            or "fEnableRemoteFXAdvancedRemoteApp" or "UseShellAppRuntimeRemoteApp" => "硬件与应用",
        "fNoRemoteDesktopWallpaper" or "ColorDepth" or "MaxMonitors" or "MaxXResolution" or "MaxYResolution" => "显示",
        "MaxDisconnectionTime" or "MaxIdleTime" or "MaxConnectionTime" or "fResetBroken" => "会话时限",
        "PerSessionTempDir" or "DeleteTempDirsOnExit" => "临时目录",
        _ => "连接与网络",
    };

    private void AddPolicyFilters()
    {
        var groups = _policyRows.Select(row => PolicyGroup(row.Setting.Name)).ToArray();
        foreach (string group in groups.Distinct().Prepend("全部"))
        {
            int count = group == "全部" ? groups.Length : groups.Count(g => g == group);
            var choice = new RadioButton
            {
                Content = $"{group} {count}", Style = (Style)FindResource("DesktopChoice"),
                FontSize = 11, Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(0, 0, 5, 4),
            };
            choice.Checked += (_, _) =>
            {
                for (int i = 0; i < groups.Length; i++)
                    RdpPolicyRows.Children[i].Visibility = group == "全部" || groups[i] == group
                        ? Visibility.Visible : Visibility.Collapsed;
                RdpPolicyList.ScrollToTop();
            };
            RdpPolicyGroups.Children.Add(choice);
            if (group == "全部") choice.IsChecked = true;
        }
    }

    private void PopulateRdpPolicy(Dictionary<string, int?> current)
    {
        _policyPopulating = true;
        try
        {
            ClearRdpPolicy();
            foreach (var setting in RdpGroupPolicy.Items)
            {
                int? value = current[setting.Name];
                if (setting.Name == LegacyRdpFramePolicy && value == null) continue;
                bool frameRate = setting.Name == RdpGroupPolicy.Frames;
                Control input;
                if (setting.Min.HasValue)
                {
                    var number = new TextBox { Style = (Style)FindResource("GlassTextBox") };
                    number.TextChanged += frameRate ? RdpFrameRateInput_Changed : RdpPolicyInput_Changed;
                    input = number;
                }
                else
                {
                    var options = setting.Options.ToList();
                    if (!options.Any(option => option.Value == value))
                        options.Add(new(value, FormatRdpPolicyValue(setting, value)));
                    var choice = new ComboBox { ItemsSource = options, DisplayMemberPath = nameof(RdpGroupPolicy.Option.Label) };
                    choice.SelectionChanged += RdpPolicyInput_Changed;
                    input = choice;
                }
                input.FontSize = 11;
                input.MinHeight = 26;
                string currentValue = FormatRdpPolicyValue(setting, value);
                string hint = frameRate ? $"输入 1 到 60 的整数（FPS）。{setting.Hint}"
                    : setting.Min is int min
                    ? $"{setting.Hint} 输入 {min} 到 {setting.Max}，留空为未配置。" : setting.Hint;
                AutomationProperties.SetName(input, setting.Label);
                AutomationProperties.SetHelpText(input, $"当前：{currentValue}。{hint}");

                var preview = frameRate ? new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0), Visibility = Visibility.Collapsed } : null;
                if (preview != null) AutomationProperties.SetLiveSetting(preview, AutomationLiveSetting.Polite);
                var row = new RdpPolicyRow(setting, input, preview);
                _policyRows.Add(row);
                SetRdpPolicyInput(row, value);

                var title = new TextBlock { Text = setting.Label, FontSize = 12, FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap };
                title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
                var description = new TextBlock { Text = hint, FontSize = 11, TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0) };
                description.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                var detail = new StackPanel { Children = { title, description } };
                var active = new TextBlock { Text = $"当前：{currentValue}", FontSize = 11,
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };
                active.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                var values = new StackPanel { Margin = new Thickness(10, 0, 0, 0), Children = { input, active } };
                if (preview != null && input is TextBox frameInput)
                {
                    values.Children.Add(preview);
                    var restore = new Button
                    {
                        Content = "恢复默认", Style = (Style)FindResource("GhostButton"), FontSize = 11,
                        Padding = new Thickness(6, 2, 6, 2), Margin = new Thickness(0, 4, 0, 0),
                        HorizontalAlignment = HorizontalAlignment.Left
                    };
                    AutomationProperties.SetName(restore, "恢复默认帧率上限");
                    AutomationProperties.SetHelpText(restore, "将帧率上限预览为系统默认，需要同步才会应用。");
                    restore.Click += (_, _) =>
                    {
                        _frameRateEdited = true;
                        if (frameInput.Text.Length == 0) UpdateRdpPolicyEditor();
                        else frameInput.Clear();
                    };
                    values.Children.Add(restore);
                }
                Grid.SetColumn(values, 1);
                var layout = new Grid
                {
                    ColumnDefinitions = { new() { Width = new GridLength(2, GridUnitType.Star) },
                        new() { Width = new GridLength(1, GridUnitType.Star), MinWidth = 124 } },
                    Children = { detail, values }
                };
                var separator = new Border { Padding = new Thickness(0, 7, 0, 7), BorderThickness = new Thickness(0, 1, 0, 0),
                    Child = layout };
                separator.SetResourceReference(Border.BorderBrushProperty, "StrokeSoft");
                RdpPolicyRows.Children.Add(separator);
            }
            _policyOriginal = current;
            AddPolicyFilters();
        }
        finally { _policyPopulating = false; }
    }

    private static string FormatRdpPolicyValue(RdpGroupPolicy.Setting setting, int? value)
    {
        if (setting.Name == RdpGroupPolicy.Frames)
            return value == null ? "系统默认" : RdpGroupPolicy.FrameRate(value) switch
            {
                60 => "请求 60 FPS",
                int fps => $"约 {fps} FPS",
                _ => "未知帧率（保留现有设置）"
            };
        if (setting.Name == LegacyRdpFramePolicy)
            return value == null ? "系统默认" : RdpGroupPolicy.FrameRate(value) is int legacyFps
                ? $"保留旧设置（约 {legacyFps} FPS）" : "保留旧设置";
        return setting.Options.FirstOrDefault(option => option.Value == value)?.Label ??
            (value is not int number ? "未配置" : setting.Min.HasValue ? number.ToString(CultureInfo.InvariantCulture) : $"未识别值（{number}）");
    }

    private static string FormatRdpPolicyPreview(RdpPolicyRow row, int? value)
    {
        if (row.Setting.Name == RdpGroupPolicy.Frames && row.Input is TextBox input &&
            TryParseRdpPolicyNumber(row.Setting, input.Text.Trim(), out int requested) &&
            RdpGroupPolicy.FrameRate(value) is int actual && actual != requested)
            return $"请求 {requested} FPS（折算约 {actual} FPS）";
        return FormatRdpPolicyValue(row.Setting, value);
    }

    private static int? RdpPolicyDisplayNumber(RdpGroupPolicy.Setting setting, int? value) =>
        setting.Name == RdpGroupPolicy.Frames ? RdpGroupPolicy.FrameRate(value) : value;

    private static bool TryParseRdpPolicyNumber(RdpGroupPolicy.Setting setting, string text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= setting.Min && value <= setting.Max;

    private static void SetRdpPolicyInput(RdpPolicyRow row, int? value)
    {
        if (row.Input is TextBox number)
            number.Text = RdpPolicyDisplayNumber(row.Setting, value)?.ToString(CultureInfo.InvariantCulture) ?? "";
        else if (row.Input is ComboBox choice)
            choice.SelectedItem = choice.Items.OfType<RdpGroupPolicy.Option>().First(option => option.Value == value);
    }

    private RdpPolicyDraft? ReadRdpPolicyDraft()
    {
        if (_policyOriginal is not { } original) return null;
        var values = new Dictionary<string, int?>(original, StringComparer.Ordinal);
        var changes = new List<RdpPolicyRow>();
        string? error = null;
        foreach (var row in _policyRows)
        {
            var (setting, input, _) = row;
            string key = setting.Name;
            int? value = original[key];
            if (input is TextBox number)
            {
                string text = number.Text.Trim();
                int? originalDisplay = RdpPolicyDisplayNumber(setting, value);
                bool frameRate = key == RdpGroupPolicy.Frames;
                if (text.Length == 0)
                {
                    if (!frameRate || _frameRateEdited) value = null;
                }
                else if (text != originalDisplay?.ToString(CultureInfo.InvariantCulture))
                {
                    if (TryParseRdpPolicyNumber(setting, text, out int parsed))
                    {
                        if (!frameRate) value = parsed;
                        else if (parsed != originalDisplay) value = RdpGroupPolicy.FrameInterval(parsed);
                    }
                    else error ??= $"{setting.Label}需要填写 {setting.Min} 到 {setting.Max} 的整数，或留空。";
                }
            }
            else if (input is ComboBox { SelectedItem: RdpGroupPolicy.Option option }) value = option.Value;

            values[key] = value;
            if (value != original[key]) changes.Add(row);
        }

        if (error == null && changes.Count > 0)
        {
            try { _ = RdpGroupPolicy.Changes(original, values); }
            catch (ArgumentException ex) { error = ex.Message; }
        }
        return new(values, changes, error);
    }

    private void RdpPolicyInput_Changed(object sender, RoutedEventArgs e)
    {
        if (!_policyPopulating) UpdateRdpPolicyEditor();
    }

    private void RdpFrameRateInput_Changed(object sender, RoutedEventArgs e)
    {
        if (_policyPopulating) return;
        _frameRateEdited = true;
        UpdateRdpPolicyEditor();
    }

    private void RdpPolicyPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string levelText } ||
            !int.TryParse(levelText, NumberStyles.None, CultureInfo.InvariantCulture, out int level) || level is < 0 or > 2 ||
            _policyOriginal is not { } original || _policyReading || _rdpOperationRunning) return;

        var preset = RdpGroupPolicy.Preset(level);
        _policyPopulating = true;
        try
        {
            foreach (var row in _policyRows)
            {
                var setting = row.Setting;
                string key = setting.Name;
                if (!preset.TryGetValue(key, out int? value) || !setting.Options.Any(option => option.Value == original[key])) continue;
                if (key == "AVC444ModePreferred" && value == null && original[key] == 0) value = 0;
                SetRdpPolicyInput(row, value);
            }
        }
        finally { _policyPopulating = false; }
        SetPolicyFeedback(RdpPolicyStatusText, $"已预览「{((Button)sender).Content}」。");
        UpdateRdpPolicyEditor();
    }

    private void BtnDiscardRdpPolicy_Click(object sender, RoutedEventArgs e)
    {
        if (_policyOriginal is not { } original || _policyReading || _rdpOperationRunning) return;
        _policyPopulating = true;
        try
        {
            _frameRateEdited = false;
            foreach (var row in _policyRows) SetRdpPolicyInput(row, original[row.Setting.Name]);
        }
        finally { _policyPopulating = false; }
        SetPolicyFeedback(RdpPolicyStatusText, "已放弃预览修改。");
        UpdateRdpPolicyEditor();
    }

    private async void BtnApplyRdpPolicy_Click(object sender, RoutedEventArgs e)
    {
        if (_policyOriginal is not { } original || !_canSyncRdpPolicy || _policyReading || _rdpOperationRunning ||
            ReadRdpPolicyDraft() is not { Error: null, Changes.Count: > 0 } draft) return;

        bool restart = RdpGroupPolicy.NeedsRestart(original, draft.Values);
        var differences = draft.Changes.Select(row =>
        {
            var setting = row.Setting;
            return $"{setting.Label}：{FormatRdpPolicyValue(setting, original[setting.Name])} → " +
                FormatRdpPolicyPreview(row, draft.Values[setting.Name]);
        });
        string confirmation = "将所列改动同步到本机，组策略及帧率注册表设置对本机所有用户的 RDP 会话生效。\n\n" + string.Join("\n", differences) +
            "\n\n同步不会自动重启 Windows 或远程桌面服务。图形设置请在新建的远程桌面会话中确认。" +
            (restart ? "\n更改帧率上限或切换 WDDM 驱动后需手动重启 Windows。" : "");
        if (!Dialogs.Confirm(confirmation, "同步远程桌面组策略")) return;

        Dictionary<string, int?>? updated = null;
        await RunRemoteDesktopOperationAsync("正在同步远程桌面组策略…", async () =>
        {
            var result = await RdpGroupPolicy.ApplyAsync(original, draft.Values);
            if (!result.ok) return result;
            try { updated = await Task.Run(ReadRdpPolicySnapshot); }
            catch (Exception ex) { result.message += $" 重新读取当前值失败。{ex.GetBaseException().Message}"; }
            return result;
        }, message => SetPolicyFeedback(RdpPolicyStatusText, message), (ok, message) =>
        {
            if (ok)
            {
                if (updated != null) PopulateRdpPolicy(updated);
                else ClearRdpPolicy();
            }
            SetPolicyFeedback(RdpPolicyStatusText, message, error: !ok || updated == null);
        }, "RDP");
    }

    private void UpdateRdpPolicyEditor()
    {
        var draft = ReadRdpPolicyDraft();
        bool idle = !_policyReading && !_rdpOperationRunning;
        BtnReadRdpPolicy.IsEnabled = idle;
        RdpPolicyGroups.IsEnabled = RdpPolicyPresets.IsEnabled = RdpPolicyRows.IsEnabled = idle && draft != null;
        RdpPolicyList.Visibility = draft != null ? Visibility.Visible : Visibility.Collapsed;
        BtnDiscardRdpPolicy.IsEnabled = idle && draft?.IsEdited == true;
        BtnApplyRdpPolicy.IsEnabled = idle && _canSyncRdpPolicy && draft is { Error: null, Changes.Count: > 0 };

        if (draft != null && _policyRows.FirstOrDefault(row => row.Preview != null) is { Input: TextBox frameInput, Preview: { } preview } frame)
        {
            string text = frameInput.Text.Trim();
            bool show = _frameRateEdited && (text.Length == 0 || TryParseRdpPolicyNumber(frame.Setting, text, out _));
            SetPolicyFeedback(preview, show ? $"预览：{FormatRdpPolicyPreview(frame, draft.Values[RdpGroupPolicy.Frames])}" : "");
        }

        string message = "";
        if (idle && draft != null)
        {
            message = draft.Error ?? (draft.Changes.Count > 0 ? $"有 {draft.Changes.Count} 项修改待同步。" : "");
            if (draft.Error == null && draft.Changes.Count > 0 && RdpGroupPolicy.NeedsRestart(_policyOriginal!, draft.Values))
                message += " 更改帧率上限或切换 WDDM 驱动后需手动重启 Windows。";
            if (!_canSyncRdpPolicy) message += " 当前可预览，管理员权限下可同步。";
        }
        SetPolicyFeedback(RdpPolicyDraftStatusText, message.Trim(), error: idle && draft?.Error != null);
    }

    private static void SetPolicyFeedback(TextBlock target, string message, bool error = false)
    {
        bool changed = target.Text != message;
        target.Text = message;
        target.SetResourceReference(TextBlock.ForegroundProperty, error ? "RoseBrush" : "TextSecondary");
        target.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (changed && target.IsVisible && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(target)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
