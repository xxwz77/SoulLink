using System.Linq;
using System.Windows;
using SoulLink.Models;
using SoulLink.Views;

namespace SoulLink.Services
{
    public static class Dialogs
    {
        // A rounded Border paints rounded corners but does not clip the themed backdrop.
        internal static void ClipRoundedFrame(System.Windows.Controls.Border frame)
        {
            frame.SizeChanged += (_, e) =>
            {
                var radius = frame.CornerRadius.TopLeft;
                frame.Clip = new System.Windows.Media.RectangleGeometry(new Rect(e.NewSize), radius, radius);
            };
        }

        internal static bool RemoveConnection(Account account)
        {
            if (!Confirm($"确定移除「{account.Caption}」的 RDP 连接？Windows 用户会保留。移除后可选择是否清理关联数据。",
                "移除连接", true) || !AccountConfigurationRemoval.Detach(App.Config, account)) return false;
            ConfigStore.Save(App.Config);
            LanAgentHost.AccountRemoved(account);
            return true;
        }

        internal static void OfferRemovedAccountCleanup(string user, params Account[] removed)
        {
            var dialog = new AppDialog("是否删除全部关联数据？",
                $"已移除「{user}」。删除全部数据会清理专属快捷动作、一条龙、自动化及账号设置。"
                + "下次正常启动时清理本机运行记录、背包历史、米游社历史及登录凭据。\n\n"
                + "其他连接仍在使用的数据、原始日志、备份及 BetterGI 的源文件会保留。此操作无法撤销。",
                confirmation: true, danger: true)
            {
                Owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
                    ?? Application.Current?.MainWindow
            };
            dialog.OfferCleanup("删除全部关联数据");
            if (dialog.ShowDialog() != true) return;
            AccountConfigurationRemoval.Purge(App.Config, removed.Select(a => a.Id), removed.Select(a => a.UserName).Append(user));
            ConfigStore.Save(App.Config);
        }

        public static bool Confirm(string message, string title = "SoulLink", bool danger = false)
            => ConfirmCore(message, title, danger, null);

        internal static bool ConfirmAction(string message, string title, string action)
            => ConfirmCore(message, title, false, action);

        private static bool ConfirmCore(string message, string title, bool danger, string? action)
        {
            var dialog = new AppDialog(title, message, true, danger)
            {
                Owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
                        ?? Application.Current?.MainWindow
            };
            if (action != null) dialog.SetConfirmationAction(action);
            return dialog.ShowDialog() == true;
        }

        public static void Info(string message, string title = "SoulLink")
        {
            var dialog = new AppDialog(title, message)
            {
                Owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
                        ?? Application.Current?.MainWindow
            };
            dialog.ShowDialog();
        }
    }
}
