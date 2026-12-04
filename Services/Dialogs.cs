using System.Linq;
using System.Windows;
using SoulLink.Views;

namespace SoulLink.Services
{
    internal enum AccountRemovalChoice { Cancel, KeepHistory, DeleteHistory }

    public static class Dialogs
    {
        internal static AccountRemovalChoice ConfirmAccountRemoval(string user)
        {
            var dialog = new AppDialog("移除账号",
                $"移除 {user} 时，是否一并删除本机数据库中的运行记录、背包历史和米游社历史？\n\n"
                + "选择删除后，SoulLink 下次启动时清理该账号的数据库记录。原始日志和备份文件会保留。",
                confirmation: true, danger: true)
            {
                Owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
                    ?? Application.Current?.MainWindow
            };
            dialog.OfferAccountHistoryDeletion();
            if (dialog.ShowDialog() != true) return AccountRemovalChoice.Cancel;
            return dialog.DeleteHistory ? AccountRemovalChoice.DeleteHistory : AccountRemovalChoice.KeepHistory;
        }

        public static bool Confirm(string message, string title = "SoulLink", bool danger = false)
        {
            var dialog = new AppDialog(title, message, true, danger)
            {
                Owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
                        ?? Application.Current?.MainWindow
            };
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
