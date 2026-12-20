using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Services;

namespace SoulLink.CoopSeat;

// Both entry points use the same local overrides. Never look up arbitrary files
// in the dogfood image directory: its module owns the UID/session binding.
internal sealed class PotRoleImages(string profile, Func<string, byte[]?> shared)
{
    internal const string SharedOperation = "pot-nickname-v1/";
    internal const string UpdateRequired = "当前轻量执行器不支持联机昵称核验，请更新执行器。";

    private (CoopRoleImageStore Store, string File) Location(string uid)
    {
        if (ModuleMessaging.ProfileKey != profile) throw new OperationCanceledException();
        if (!PotRoutes.ValidUid(uid)) throw new ArgumentException("请核对游戏 UID。");
        var folder = Path.Combine(AppIdentity.DataDir, "轻量执行器", "联机罐子", "昵称模板", profile);
        return (new CoopRoleImageStore(folder), Path.Combine(folder, uid + ".png"));
    }

    internal (byte[]? Image, bool Custom) Read(string uid)
    {
        var (store, file) = Location(uid);
        try { _ = File.GetAttributes(file); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (shared(uid), false);
        }
        // A broken override must not silently switch to a different identity.
        return (store.Read(file) ?? throw new InvalidDataException("独立昵称模板不可用，请重新选择截图。"), true);
    }

    internal void Save(string uid, byte[] png)
    {
        var (store, file) = Location(uid);
        store.Save(file, png, overwrite: true);
    }

    internal void Remove(string uid, byte[] displayed)
    {
        var (store, file) = Location(uid);
        store.DeleteIfUnchanged(file, displayed);
    }

    internal Job Attach(Job job)
    {
        if (job.Solo || job.PotRoleImages != null || !PotRoutes.ValidJob(job)) throw new InvalidDataException();
        var images = new Dictionary<string, byte[]>();
        try
        {
            foreach (var uid in job.Members)
                if (PotRoutes.RequiresPeerCheck(job, uid) && Read(uid).Image is { } png)
                    images.Add(uid, png);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            const string message = "昵称模板读取失败，请在角色配置中核对本轮房主和队员的截图。";
            var error = new InvalidDataException(message, ex);
            error.Data["SoulLink.GameAutomation.UserMessage"] = message;
            throw error;
        }
        return images.Count == 0 ? job : job with { PotRoleImages = images };
    }
}

internal sealed class PotImageEditor : StackPanel
{
    private readonly TextBox uid = new() { Width = 120, MaxLength = 10, VerticalAlignment = VerticalAlignment.Center };
    private readonly Image preview = new() { MaxWidth = 180, Height = 32, Margin = new(10, 0, 10, 0) };
    private readonly TextBlock source = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly Button change = ActionButton("选择独立截图"), reset = ActionButton("移除独立截图");
    private PotRoleImages? images;
    private byte[]? displayed;
    private (string Profile, string Uid, string Account)? current;

    private static Button ActionButton(string text)
    {
        var button = new Button { Content = text, Margin = new(0, 5, 10, 5), Padding = new(12, 5, 12, 5) };
        button.SetResourceReference(StyleProperty, "GhostButton");
        return button;
    }

    internal PotImageEditor(bool editUid)
    {
        AutomationProperties.SetName(uid, "昵称模板对应的游戏 UID");
        AutomationProperties.SetName(preview, "当前核验用的昵称截图");
        if (!editUid) uid.Visibility = Visibility.Collapsed;
        var reload = ActionButton("刷新模板");
        reload.Click += (_, _) => Refresh();
        Children.Add(new TextBlock { Text = "联机昵称核验", FontWeight = FontWeights.SemiBold, Margin = new(0, 8, 0, 4) });
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Text =
            (editUid ? "填写房主或队员的 UID。" : "按上方 UID 设置。") +
            "优先使用独立截图，其次复用本机联机狗粮的同 UID 截图。没有截图时只核对完整 UID。截图仅在本机使用，修改立即保存。" };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        Children.Add(hint);
        Children.Add(new WrapPanel { Margin = new(0, 6, 0, 0), Children = { uid, preview, source } });
        Children.Add(new WrapPanel { Children = { change, reset, reload } });
        uid.TextChanged += (_, _) => Refresh();
        change.Click += (_, _) => Edit(true);
        reset.Click += (_, _) => Edit(false);
    }

    internal void Bind(string profile, string account, string gameUid, Func<string, byte[]?> shared)
    {
        if (current == (profile, gameUid, account)) return;
        current = (profile, gameUid, account);
        images = new(profile, shared);
        if (uid.Text != gameUid) uid.Text = gameUid;
        else Refresh();
    }

    private void Refresh()
    {
        preview.Source = null;
        displayed = null;
        reset.IsEnabled = false;
        change.IsEnabled = images != null && PotRoutes.ValidUid(uid.Text);
        if (!change.IsEnabled) { source.Text = "请填写 9 至 10 位 UID。"; return; }
        try
        {
            var (image, custom) = images!.Read(uid.Text);
            preview.Source = CoopRoleImage.Preview(image);
            if (custom) displayed = image;
            reset.IsEnabled = custom;
            source.Text = custom ? "罐子独立截图" : image != null ? "复用联机狗粮截图" : "仅核对完整 UID";
        }
        catch (Exception) { source.Text = "读取失败，请重新选择截图或检查登录状态。"; }
    }

    private void Edit(bool replace)
    {
        if (images is not { } store) return;
        string target = uid.Text;
        try
        {
            byte[]? image = null;
            if (replace)
            {
                var picker = new Microsoft.Win32.OpenFileDialog
                {
                    Title = $"选择 {target} 的游戏昵称区域截图", Filter = "昵称截图|*.png;*.jpg;*.jpeg;*.bmp"
                };
                if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
                image = CoopRoleImage.ReadFile(picker.FileName);
            }
            if (images != store || target != uid.Text || !IsEnabled) return;
            if (image != null) store.Save(target, image);
            else if (displayed != null) store.Remove(target, displayed);
            Refresh();
            if (!replace && reset.IsEnabled) source.Text = "截图已变更或无法移除，请核对后重试。";
        }
        catch (ArgumentException ex) { source.Text = ex.Message; }
        catch (Exception) { source.Text = "无法更新昵称截图，请检查登录状态和文件权限。"; }
    }
}
