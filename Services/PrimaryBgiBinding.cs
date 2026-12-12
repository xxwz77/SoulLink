using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SoulLink.Models;
using SoulLink.Relay;

namespace SoulLink.Services;

// Keep the desktop account's durable ID. The remote desktop alias is not a saved RDP connection.
internal static class PrimaryBgiBinding
{
    internal static List<Account> Rows(AppConfig config)
    {
        // Local BGI paths are keyed by Windows login. Paired machines have their own binding.
        var rows = AccountScope.Accounts(config).Where(CanConfigurePath).ToList();
        if (AccountScope.OnlyAutomationAccounts(config)) return rows;
        if (!rows.Any(a => AccountScope.IsPrimaryUser(a, config)))
            rows.Insert(0, new Account { UserName = SessionService.CurrentUser, DisplayName = "主会话" });
        return rows.OrderByDescending(a => AccountScope.IsPrimaryUser(a, config)).ToList();
    }

    internal static void Validate(AppConfig config, Account row, string? path)
    {
        var matches = config.Accounts.Where(a => AccountScope.IsPrimaryUser(a, config)).Take(2).ToArray();
        if (AccountScope.OnlyAutomationAccounts(config) || !AccountScope.IsPrimaryUser(row, config) ||
            (matches.Length == 1 && !ReferenceEquals(matches[0], row)))
            throw new InvalidOperationException("主会话设置已更改，请刷新后重试。");
        if (matches.Length > 1)
            throw new InvalidOperationException("有多个本机账号匹配主会话，请先核对重复的账号配置。");
        if (string.IsNullOrWhiteSpace(row.Id) || row.Id == QuickActionPlan.PrimaryId ||
            config.Accounts.Any(account => account?.Id == row.Id && !ReferenceEquals(account, row)))
            throw new InvalidOperationException("主会话账号标识无效或重复，请先修正账号配置。");
        if (path == null) return;
        if (!BgiSessionLaunch.TryExecutable(path, out var exe) || !File.Exists(exe))
            throw new InvalidDataException("请选择本机的 BetterGI.exe。");
        if (BgiPathResolver.HasSharedBoundDirectory(row.UserName, exe))
            throw new InvalidOperationException("这个 BetterGI 目录已绑定给其他账号，请为主会话选择独立目录。");
    }

    private static bool CanConfigurePath(Account account) => !AccountScope.IsLanAgentPaired(account) &&
        (!AccountScope.IsPrimaryUser(account.UserName) || AccountScope.UsesLocalDelivery(account));

    internal static void ValidateSettingsRow(AppConfig config, Account row)
    {
        if (AccountScope.IsPrimaryUser(row, config))
            Validate(config, row, path: null);
        else if (!config.Accounts.Contains(row) || !AccountScope.IsAllowed(row, config) || !CanConfigurePath(row))
            throw new InvalidOperationException("账号设置已更改，请刷新后重试。");
    }

    internal static bool Clear(Account row, string accountId, string userName)
    {
        var config = App.Config;
        if (row.Id != accountId || row.UserName != userName || !config.Accounts.Contains(row))
            throw new InvalidOperationException("账号设置已更改，请刷新后重试。");
        ValidateSettingsRow(config, row);
        if (!BgiPathResolver.IsPinned(userName)) return false;
        BgiDataCenter.ClearPath(userName);
        return true;
    }

    internal static void Bind(Account row, string path)
    {
        var config = App.Config;
        Validate(config, row, path);
        if (QuickActionPlan.ResolveCurrentPrimarySession() is not { } primary ||
            !QuickActionPlan.CanUseCurrentPrimarySession(row, primary))
            throw new InvalidOperationException("请在本机主桌面使用当前登录用户绑定 BetterGI。");

        // A fresh installation may have no RDP accounts at all. Only persist the row on explicit binding.
        var settings = config.Settings;
        string user = row.UserName;
        settings.BgiPaths.TryGetValue(user, out var oldPath);
        bool pinned = settings.BgiPinnedUsers.Contains(user, StringComparer.OrdinalIgnoreCase);
        settings.BgiKnownPaths.TryGetValue(user, out var known);
        var oldKnown = known?.ToList();
        var key = user.Trim().ToUpperInvariant();
        settings.BgiUpdateActions.TryGetValue(key, out var update);
        bool add = !config.Accounts.Contains(row);
        if (add) config.Accounts.Add(row);
        try
        {
            BgiPathResolver.Pin(user, path);
            ConfigStore.SaveConfirmed(config);
        }
        catch
        {
            if (add) config.Accounts.Remove(row);
            if (oldPath == null) settings.BgiPaths.Remove(user); else settings.BgiPaths[user] = oldPath;
            if (!pinned) settings.BgiPinnedUsers.RemoveAll(u => string.Equals(u, user, StringComparison.OrdinalIgnoreCase));
            if (oldKnown == null) settings.BgiKnownPaths.Remove(user); else settings.BgiKnownPaths[user] = oldKnown;
            if (update == null) settings.BgiUpdateActions.Remove(key); else settings.BgiUpdateActions[key] = update;
            BgiPathResolver.InvalidateCache(user);
            throw;
        }
        BgiDataCenter.Invalidate(user);
    }
}
