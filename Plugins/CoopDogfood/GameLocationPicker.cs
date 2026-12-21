using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using SoulLink.CoopSeat;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed class GameLocationPicker : StackPanel
{
    private readonly TextBlock path = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 3, 0, 5) };
    private readonly TextBlock hint = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button clear;
    private string? account;
    private string? profile;
    private string? current;
    internal bool Choosing { get; private set; }

    internal GameLocationPicker()
    {
        Margin = new(0, 6, 0, 10);
        var actions = new WrapPanel();
        actions.Children.Add(new TextBlock { Text = "原神位置", FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 12, 0) });
        Children.Add(actions);
        Children.Add(path);
        Children.Add(hint);
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AutomationProperties.SetLiveSetting(hint, AutomationLiveSetting.Polite);
        Button Add(string text, Func<string, string?> action)
        {
            var button = new Button { Content = text, Margin = new(0, 2, 8, 2), Padding = new(10, 4, 10, 4) };
            button.SetResourceReference(StyleProperty, "GhostButton");
            button.Click += (_, _) => Change(action);
            actions.Children.Add(button);
            return button;
        }
        Add("浏览…", _ =>
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择原神游戏程序", CheckFileExists = true, Multiselect = false,
                Filter = "原神游戏程序|YuanShen.exe;GenshinImpact.exe",
                InitialDirectory = string.IsNullOrEmpty(current) ? "" : Path.GetDirectoryName(current) ?? ""
            };
            return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
        });
        Add("从 BGI 读取", ReadBgiPath);
        clear = Add("清除绑定", _ => "");
    }

    internal void SetAccount(string? id)
    {
        account = id;
        bool available = id != null && CoopRideRules.EngineAvailable;
        Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        if (!available) return;
        try
        {
            profile = ModuleMessaging.ProfileKey;
            var saved = GameSettings.Read(profile).GetValueOrDefault(id!)?.GamePath;
            bool manual = !string.IsNullOrWhiteSpace(saved);
            current = manual ? saved! : ImportBoundGamePath(id!);
            path.Text = current.Length == 0 ? "未读取到原神位置，请先打开原神或手动选择游戏程序。"
                : manual ? current : $"已从 BGI 导入　{current}";
            path.ToolTip = current.Length == 0 ? null : current;
            clear.IsEnabled = current.Length > 0;
            IsEnabled = true;
            hint.Text = "仅对上方所选会话生效。小号占位和盗罐共用，未运行时按绑定路径打开。正式占位可在「狗粮排程」选择发车前重启原神。";
        }
        catch (Exception error)
        {
            IsEnabled = false;
            path.Text = "无法读取游戏绑定。";
            path.ToolTip = null;
            hint.Text = "";
            ApplicationLog.Write("app", $"feature=coop_depart phase=game_binding_read error={error.GetType().Name}");
        }
    }

    private void Change(Func<string, string?> action)
    {
        if (Choosing || account is not { } id || profile is not { } key || !CoopRideRules.EngineAvailable) return;
        Choosing = true;
        try
        {
            var value = action(id);
            if (value == null || account != id || profile != key || !CoopRideRules.EngineAvailable) return;
            string chosen = value == "" ? "" : GameExecutable.Validate(value);
            GameSettings.Update(key, all => all[id] = (all.GetValueOrDefault(id) ?? new GameConfig()) with { GamePath = chosen, SkipImport = chosen.Length == 0 });
            SetAccount(id);
            hint.Text = chosen == "" ? "已清除手动绑定。" : "已绑定当前会话。启动后请自行登录、进入世界并选好出战角色。";
        }
        catch (InvalidDataException error) { hint.Text = error.Message; }
        catch (Exception error)
        {
            hint.Text = "位置读取或保存失败，请用「浏览」选择游戏程序。";
            ApplicationLog.Write("app", $"feature=coop_depart phase=game_binding_save error={error.GetType().Name}");
        }
        finally { Choosing = false; }
    }

    internal static string ImportBoundGamePath(string id)
    {
        var profile = ModuleMessaging.ProfileKey;
        var config = GameSettings.Read(profile).GetValueOrDefault(id) ?? new GameConfig();
        if (!string.IsNullOrWhiteSpace(config.GamePath) || config.SkipImport) return config.GamePath;
        var imported = GameSettings.ResolveGamePath(id, null);
        if (imported.Length > 0)
            GameSettings.Update(profile, all => all[id] = (all.GetValueOrDefault(id) ?? new GameConfig()) with { GamePath = imported });
        return imported;
    }

    private static string ReadBgiPath(string id)
    {
        var target = CoopRideLaunch.LocalAccounts().Single(a => a.Id == id);
        string exe = AccountScope.IsPrimaryUser(target) ? BgiPathResolver.GetBoundPath(target.UserName) :
            BgiPathResolver.GetPath(target.UserName);
        return GameSettings.ReadBgiGamePath(exe);
    }
}
