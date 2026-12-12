using System;
using System.Collections.Generic;
using System.Linq;
using SoulLink.Models;

namespace SoulLink.Services;

public static partial class QuickActionPlan
{
    public const string PrimaryId = PrimarySessionRemote.AccountId;
    internal const string AuthorizationChangedMessage = "快捷动作的执行权限已变更。";

    internal static bool IsAuthorized(Func<bool>? authorize)
    {
        try { return authorize?.Invoke() != false; }
        catch { return false; }
    }

    public static bool IsBatch(ActionItem action) => action.Steps is { Count: > 0 };

    public static bool IncludesTarget(ActionItem action, string targetId)
        => Targets(action).Contains(targetId, StringComparer.Ordinal);

    internal static Account? ConfiguredPrimaryAccount(AppConfig config)
        => AccountScope.Accounts(config).Where(account => account.Id != PrimaryId &&
                !string.IsNullOrWhiteSpace(account.Id) && AccountScope.IsPrimaryUser(account, config))
            .Take(2).ToArray() is [var primary] &&
            config.Accounts.Count(account => account?.Id == primary.Id) == 1 ? primary : null;

    public static IEnumerable<string> Targets(ActionItem action)
    {
        IEnumerable<ActionItem> steps = IsBatch(action) ? action.Steps : [action];
        return steps.Where(step => step != null && !IsBatch(step) && !string.IsNullOrWhiteSpace(step.AccountId))
            .Select(step => step.AccountId)
            .Distinct(StringComparer.Ordinal);
    }
}
