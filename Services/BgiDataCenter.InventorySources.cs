using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SoulLink.Services;

public static partial class BgiDataCenter
{
    private static readonly JsonSerializerOptions InventorySourceJson = new() { AllowDuplicateProperties = false };

    static partial void ResolveInventoryReader(string user, ref InventoryReader? reader)
    {
        const string moduleId = DesktopPlugins.GameArchiveId;
        var plugin = DesktopPlugins.GetActive(moduleId);
        if (plugin is not SoulLink.Plugins.IDesktopDataSource || !ValidInventoryToken(user, 128) ||
            RemoteLink.DesktopPluginSession is not { } session || !RemoteLink.State.SignedIn) return;

        var config = App.Config;
        var accounts = AccountScope.Accounts(config).Where(a =>
            string.Equals(a.UserName, user, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (accounts.Length != 1) throw new InventoryFault(404, "账号未配置或不在管理范围内");
        string id = accounts[0].Id;

        // Same-name logins must not inherit the previous login's in-flight responses.
        void Check()
        {
            if (!ReferenceEquals(plugin, DesktopPlugins.GetActive(moduleId)) ||
                !ReferenceEquals(session, RemoteLink.DesktopPluginSession) || !RemoteLink.State.SignedIn ||
                !ReferenceEquals(config, App.Config) ||
                !AccountScope.Accounts(config).Where(a => string.Equals(a.UserName, user,
                    StringComparison.OrdinalIgnoreCase)).Select(a => a.Id).SequenceEqual([id]))
                throw new InventoryFault(409, "档案或会话已切换，请刷新。");
        }

        InventoryFeed? Read()
        {
            try
            {
                Check();
                byte[] bytes;
                try { bytes = ModuleMessaging.ModuleData(moduleId, "inventory-v1", id); }
                catch (NotSupportedException) { Check(); return null; }
                Check();
                if (bytes is { Length: 0 }) return null;
                if (bytes is null || bytes.Length > 16 * 1024 * 1024) throw new InvalidDataException();
                var data = JsonSerializer.Deserialize<InventoryFeed>(bytes, InventorySourceJson);
                if (data is not { Version: 1, Profile: not null, Scans.Length: > 0 and <= 31 } ||
                    data.AccountId != id || !IsInventoryArchiveProfile(data.Profile.Id) ||
                    !ValidInventoryToken(data.Profile.Name, 128)) throw new InvalidDataException();

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var previous = DateTime.MaxValue;
                foreach (var scan in data.Scans)
                {
                    if (scan == null || scan.Id is not { Length: 32 } || !scan.Id.All(char.IsAsciiHexDigit) ||
                        !seen.Add(scan.Id) || !ValidInventoryToken(scan.Name, 128) ||
                        scan.ScannedAt == default || scan.ScannedAt > previous ||
                        !double.IsFinite(scan.DurationSeconds) || scan.DurationSeconds < 0 ||
                        scan.Categories == null || scan.Categories.Any(c =>
                            c == null || !ValidInventoryToken(c.Name, 120) || c.Items == null ||
                            c.Items.Any(v => v == null || !ValidInventoryToken(v.Name, 160) || v.Count < 0)))
                        throw new InvalidDataException();
                    previous = scan.ScannedAt;
                }
                Check();
                return data;
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or UnauthorizedAccessException)
            { throw new InventoryFault(409, "档案来源已切换，请重新选择。"); }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or SqliteException or IOException)
            { throw new InventoryFault(503, "游戏档案暂时无法读取，请在桌面检查所选来源。"); }
        }
        reader = new(accounts[0].UserName, Read, Check);
    }
}
