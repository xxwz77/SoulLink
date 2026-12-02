using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

internal static class WorkbenchCopyMenu
{
    internal static void Populate(ContextMenu menu, FrameworkElement placement, string kind, string id, Action refresh,
        Func<Account, AppConfig, bool>? canManage = null)
    {
        canManage ??= (account, config) => account.Id == QuickActionPlan.PrimaryId || AccountScope.IsAllowed(account, config);
        var config = App.Config;
        var primary = kind == "action" ? ActionEditorWindow.PrimaryAccount : null;
        var preview = WorkbenchCopyService.Preview(config, kind, id, account => canManage(account, config), primary);
        var copy = new MenuItem { Header = "复制到会话", IsEnabled = preview.Ok && preview.Targets.Any() };
        menu.Items.Clear();
        menu.Items.Add(copy);
        if (!copy.IsEnabled)
        {
            copy.ToolTip = preview.Ok ? "暂无有管理权限的目标会话" : preview.Message;
            ToolTipService.SetShowOnDisabled(copy, true);
            return;
        }

        foreach (var target in preview.Targets)
        {
            var item = new MenuItem { Header = SessionLabel(target.Name, target.User) };
            item.Click += (_, _) =>
            {
                menu.IsOpen = false;
                var owner = Window.GetWindow(placement);
                if (preview.MultipleSessions)
                {
                    string sessions = string.Join("、", preview.Sessions.Select(session => SessionLabel(session.Name, session.User)));
                    string task = kind == "automation" ? "流程" : "快捷动作";
                    if (!ThemedMessage.Confirm(owner, "确认复制到会话",
                            $"此{task}使用多个会话（{sessions}）。复制后，所有会话将改为「{item.Header}」。继续复制吗？")) return;
                }

                var current = App.Config;
                var result = WorkbenchCopyService.Copy(current, kind, id, target.Id, preview.Revision, preview.MultipleSessions,
                    account => canManage(account, current), primary);
                if (!result.Ok)
                {
                    ThemedMessage.Error(owner, "复制失败", result.Message);
                    return;
                }

                refresh();
                ThemedMessage.Info(owner, "复制完成", result.Message);
            };
            copy.Items.Add(item);
        }
    }

    private static string SessionLabel(string name, string user)
        => string.IsNullOrWhiteSpace(name) ? user : string.IsNullOrWhiteSpace(user) ||
            string.Equals(name, user, StringComparison.OrdinalIgnoreCase) ? name : $"{name} · {user}";
}
