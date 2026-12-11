using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed partial class CoopMainOnlineSettingsControl
{
    private readonly TextBlock _soloDetection = new()
    {
        TextWrapping = TextWrapping.Wrap,
        Margin = new(0, 0, 0, 5),
        Visibility = Visibility.Collapsed
    };
    private (string Dragon, string Group)? _detectedSolo;

    partial void InitializeSoloDetection()
    {
        _soloDetection.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AutomationProperties.SetLiveSetting(_soloDetection, AutomationLiveSetting.Polite);
        _inputs.Children.Insert(_inputs.Children.IndexOf((UIElement)_soloDragon.Parent) + 1, _soloDetection);
    }

    partial void ResetSoloDetection()
    {
        _detectedSolo = null;
        ShowSoloDetection("");
    }

    private void DetectSoloGroup(object sender, SelectionChangedEventArgs args)
    {
        if (!_loaded || _target is not { } target) return;
        ResetSoloDetection();
        if (_soloDragon.SelectedItem is not ActionOption { Available: true, Value.Kind: CoopMainOnlineActionKind.OneDragon } dragon)
            return;

        var choices = _solo.Items.Cast<ActionOption>().Where(option => option.Available).ToArray();
        string[]? matches = FindSoloGroups(BgiPathResolver.GetPath(target.UserName), dragon.Value.Name,
            choices.Select(option => option.Value.Name).ToArray());
        if (matches is [var group])
        {
            _solo.SelectedItem = choices.Single(option => option.Value.Name == group);
            _detectedSolo = (dragon.Value.Name, group);
            ShowSoloDetection($"一条龙中的单机狗粮配置组为「{group}」。");
            return;
        }

        _solo.SelectedIndex = 0;
        ShowSoloDetection(matches switch
        {
            null => "无法读取一条龙或其中的配置组，请手动选择单机狗粮配置组。",
            { Length: 0 } => "一条龙里未识别到启用的单机狗粮脚本，请手动选择对应配置组。",
            _ => $"一条龙包含多个单机狗粮配置组（{string.Join("、", matches)}），请选择用于判断完成的配置组。"
        });
    }

    partial void VerifyDetectedSolo(string name, ref bool valid)
    {
        if (_target is not { } target || _detectedSolo is not { } detected || detected.Group != name
            || detected.Dragon != ReadAction(_soloDragon).Name) return;
        var groups = _solo.Items.Cast<ActionOption>().Where(option => option.Available).Select(option => option.Value.Name).ToArray();
        valid = FindSoloGroups(BgiPathResolver.GetPath(target.UserName), detected.Dragon, groups) is [var group] && group == name;
        if (!valid)
        {
            ResetSoloDetection();
            _solo.SelectedIndex = 0;
        }
    }

    private void ShowSoloDetection(string message)
    {
        _soloDetection.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        SetLiveText(_soloDetection, message);
    }

    internal static string[]? FindSoloGroups(string exe, string dragon, string[] groups)
    {
        if (!Path.IsPathFullyQualified(exe) || !CoopRideLaunch.ValidGroupName(dragon)
            || Path.GetDirectoryName(exe) is not { } root) return null;
        string file = Path.Combine(root, "User", "OneDragon", dragon + ".json");
        try
        {
            if (!File.Exists(file) || !CoopRideLaunch.ValidPath(root, file)) return null;
            var config = ReadObject(File.ReadAllBytes(file));
            if (config?["TaskOrder"] is not JsonArray order || config["TaskDefinitions"] is not JsonObject definitions
                || config["TaskEnabledList"] is not JsonObject enabled) return null;

            var orderedGroups = order.OfType<JsonValue>()
                .Select(id => id.TryGetValue<string>(out var key) ? key : null)
                .Where(key => key != null && enabled[key] is JsonValue flag && flag.TryGetValue<bool>(out var active) && active)
                .Select(key => definitions[key!] is JsonValue value && value.TryGetValue<string>(out var group) ? group : null)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var matches = new List<string>();
            foreach (var group in groups.Where(orderedGroups.Contains).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!CoopRideLaunch.TryReadSoloGroup(exe, group, out _, out var bytes, out _)
                    || ReadObject(bytes)?["projects"] is not JsonArray projects) return null;
                if (projects.OfType<JsonObject>().Any(project =>
                    string.Equals((string?)project["type"], "Javascript", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals((string?)project["status"], "Enabled", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals((string?)project["folderName"], DogfoodRecordReader.ScriptFolder, StringComparison.OrdinalIgnoreCase)))
                    matches.Add(group);
            }
            return matches.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static JsonObject? ReadObject(byte[] bytes)
    {
        var content = bytes.AsSpan();
        if (content.StartsWith(System.Text.Encoding.UTF8.Preamble)) content = content[3..];
        return JsonNode.Parse(content, new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject;
    }
}
