using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Microsoft.Win32;
using SoulLink.Models;
using SoulLink.Services;
using Forms = System.Windows.Forms;

namespace SoulLink.Controls;

public partial class RdpPauseMaskSettings : UserControl
{
    private static readonly SemaphoreSlim SaveGate = new(1);
    private RdpPauseMaskOptions? _loaded;
    private byte[]? _pendingImage;
    private Account? _account;
    private bool _busy;

    public bool FrontendOnly { get; set; }
    public bool SharedTransportStyle { get; set; }
    public bool AllowApplyAll { get; set; } = true;

    internal void ShowTransportPauseOption(bool available)
    {
        if (SharedTransportStyle)
            ShowMask.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
    }

    public RdpPauseMaskSettings()
    {
        InitializeComponent();
        CaptionBox.MaxLength = RdpPauseMaskOptions.MaximumTextLength;
    }

    internal void Load(Account? account = null)
    {
        var options = App.Config.Settings.GetRdpPauseMask(FrontendOnly, account);
        if (ReferenceEquals(account, _account) && options == _loaded) return;
        _account = account;
        _loaded = options;
        _pendingImage = null;
        ShowMask.Content = FrontendOnly ? "前端停止渲染时显示远端遮罩" :
            SharedTransportStyle ? "FreeRDP 图形传输暂停时显示远端遮罩" : "RDP 图形传输暂停时显示远端遮罩";
        ShowMask.IsChecked = options.Enabled;
        BackgroundKind.SelectedIndex = options.UseImage ? 1 : 0;
        ColorBox.Text = options.Color ?? "";
        CaptionBox.Text = options.Text ?? "";
        ShowCaption.IsChecked = options.ShowText;
        CaptionColorBox.Text = options.TextColor ?? "";
        ResetButton.Visibility = account != null ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.Content = account != null ? "保存到当前用户" : SharedTransportStyle ? "保存为默认样式" : "保存默认";
        ApplyAllButton.Visibility = AllowApplyAll ? Visibility.Visible : Visibility.Collapsed;
        ApplyAllButton.Content = SharedTransportStyle ? "将此样式应用到全部账号" :
            FrontendOnly ? "停渲染遮罩应用到全部" : "RDP 暂停遮罩应用到全部";
        ApplyAllButton.ToolTip = FrontendOnly
            ? "仅覆盖全部用户在「前端停止渲染」时的远端遮罩，并设为此模式的默认样式。"
            : "覆盖所有账号的远端遮罩样式，并设为默认样式。";
        ImageStatus.Text = options.ImageRevision == Guid.Empty ? "未选择图片"
            : RdpPauseMaskArtwork.HasImage(options.ImageRevision) ? "已保存图片" : "已保存的图片不可用，请重新选择";
        Status.Text = "";
    }

    private void BackgroundKind_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ImageFields == null || ColorFields == null) return;
        bool useImage = BackgroundKind.SelectedIndex == 1;
        ImageLabel.Visibility = ImageFields.Visibility = useImage ? Visibility.Visible : Visibility.Collapsed;
        ColorLabel.Visibility = ColorFields.Visibility = useImage ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ChooseColor_Click(object sender, RoutedEventArgs e)
        => ChooseColor(ColorBox, System.Windows.Media.Color.FromRgb(30, 40, 55));

    private void ChooseCaptionColor_Click(object sender, RoutedEventArgs e)
        => ChooseColor(CaptionColorBox, System.Windows.Media.Color.FromRgb(235, 240, 247));

    private void ChooseColor(TextBox box, System.Windows.Media.Color fallback)
    {
        if (Window.GetWindow(this) is not { } owner) return;
        var color = ColorText.TryParse(box.Text) ?? fallback;
        using var dialog = new Forms.ColorDialog
        {
            Color = System.Drawing.Color.FromArgb(color.R, color.G, color.B),
            FullOpen = true
        };
        if (dialog.ShowDialog(new DialogOwner(new WindowInteropHelper(owner).Handle)) == Forms.DialogResult.OK)
            box.Text = $"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}";
    }

    private sealed class DialogOwner(IntPtr handle) : Forms.IWin32Window
    {
        public IntPtr Handle => handle;
    }

    private async void ChooseImage_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not { } owner) return;
        var picker = new OpenFileDialog
        {
            Title = "选择暂停遮罩图片",
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp",
            CheckFileExists = true
        };
        if (picker.ShowDialog(owner) != true) return;
        var account = _account;
        SetEditingEnabled(false);
        Status.Text = "正在读取图片…";
        try
        {
            var image = await Task.Run(() => RdpPauseMaskArtwork.Encode(picker.FileName));
            if (!ReferenceEquals(account, _account)) return;
            _pendingImage = image;
            ImageStatus.Text = "已选择新图片";
            Status.Text = "图片尚未保存。";
        }
        catch (Exception ex) when (CustomArtworkStore.IsFileError(ex))
        {
            if (ReferenceEquals(account, _account))
                Status.Text = ex is System.IO.InvalidDataException ? ex.Message : "无法读取图片。";
        }
        finally { SetEditingEnabled(true); }
    }

    private async void Save_Click(object sender, RoutedEventArgs e) => await SaveAsync(applyAll: false, reset: false);
    private async void ApplyAll_Click(object sender, RoutedEventArgs e) => await SaveAsync(applyAll: true, reset: false);
    private async void Reset_Click(object sender, RoutedEventArgs e) => await SaveAsync(applyAll: false, reset: true);

    private async Task SaveAsync(bool applyAll, bool reset)
    {
        if (_busy) return;
        var account = _account;
        var config = App.Config;
        bool useImage = BackgroundKind.SelectedIndex == 1;
        var previous = config.Settings.GetRdpPauseMask(FrontendOnly, account);
        bool enabled = SharedTransportStyle && ShowMask.Visibility != Visibility.Visible ? previous.Enabled :
            ShowMask.IsChecked == true;
        bool requireImage = enabled || SharedTransportStyle;
        string colorText = useImage ? previous.Color ?? "" : ColorBox.Text.Trim();
        string textColor = CaptionColorBox.Text.Trim();
        string caption = CaptionBox.Text;
        bool showCaption = ShowCaption.IsChecked == true;
        byte[]? pending = _pendingImage;
        if (!reset && !useImage && !ValidateColor(ColorBox, colorText)) return;
        if (!reset && !ValidateColor(CaptionColorBox, textColor)) return;
        if (!reset && requireImage && useImage && pending == null && !RdpPauseMaskArtwork.HasImage(previous.ImageRevision))
        {
            Status.Text = "请先选择遮罩图片。";
            ImageButton.Focus();
            return;
        }

        SetEditingEnabled(false);
        Status.Text = "正在保存…";
        Guid newImage = Guid.Empty;
        var changed = new List<(Account? Account, RdpPauseMaskOptions? Options)>();
        await SaveGate.WaitAsync();
        try
        {
            if (!reset && pending != null) newImage = await Task.Run(() => RdpPauseMaskArtwork.Save(pending));
            if (!ReferenceEquals(config, App.Config) || account != null && !config.Accounts.Contains(account))
                throw new InvalidOperationException("遮罩设置的用户已变化。");
            if (!reset && requireImage && useImage && newImage == Guid.Empty && !RdpPauseMaskArtwork.HasImage(previous.ImageRevision))
                throw new InvalidOperationException("遮罩图片已变化。");
            var options = reset ? null : new RdpPauseMaskOptions
            {
                Enabled = enabled,
                UseImage = useImage,
                Color = colorText,
                Text = caption,
                ShowText = showCaption,
                TextColor = textColor,
                ImageRevision = newImage == Guid.Empty ? previous.ImageRevision : newImage
            };
            void Change(Account? target, RdpPauseMaskOptions? value)
            {
                changed.Add((target, GetStored(config.Settings, target)));
                Store(config.Settings, target, value);
            }
            Change(applyAll ? null : account, options);
            if (applyAll)
                foreach (var target in config.Accounts)
                    if (GetStored(config.Settings, target) != null) Change(target, null);
            await ConfigStore.SaveConfirmedAsync(config);
            if (ReferenceEquals(account, _account))
            {
                _loaded = null;
                Load(account);
                Status.Text = applyAll ? "已应用到全部用户" : "已保存";
            }
            foreach (var revision in changed.Select(c => c.Options?.ImageRevision ?? Guid.Empty).Distinct())
                RdpPauseMaskArtwork.DeleteIfUnused(config, revision);
        }
        catch (Exception ex) when (CustomArtworkStore.IsFileError(ex) || ex is InvalidOperationException)
        {
            foreach (var (target, old) in changed) Store(config.Settings, target, old);
            RdpPauseMaskArtwork.Delete(newImage);
            if (ReferenceEquals(account, _account)) Status.Text = "无法保存遮罩设置。";
        }
        finally
        {
            SaveGate.Release();
            SetEditingEnabled(true);
        }
    }

    private bool ValidateColor(TextBox box, string color)
    {
        if (color.Length == 0 || ColorText.TryParse(color) is { A: 255 }) return true;
        Status.Text = "请输入有效颜色，例如 #EBF0F7。";
        box.Focus();
        return false;
    }

    private RdpPauseMaskOptions? GetStored(AppSettings settings, Account? account) => account == null
        ? (FrontendOnly ? settings.RdpFrontendPauseMask : settings.RdpTransportPauseMask)
        : (FrontendOnly ? account.RdpFrontendPauseMask : account.RdpTransportPauseMask);

    private void Store(AppSettings settings, Account? account, RdpPauseMaskOptions? options)
    {
        if (account != null)
        {
            if (FrontendOnly) account.RdpFrontendPauseMask = options;
            else account.RdpTransportPauseMask = options;
        }
        else if (FrontendOnly) settings.RdpFrontendPauseMask = options;
        else settings.RdpTransportPauseMask = options;
    }

    private void SetEditingEnabled(bool enabled)
    {
        _busy = !enabled;
        ShowMask.IsEnabled = MaskFields.IsEnabled = SaveButton.IsEnabled =
            ApplyAllButton.IsEnabled = ResetButton.IsEnabled = enabled;
    }
}
