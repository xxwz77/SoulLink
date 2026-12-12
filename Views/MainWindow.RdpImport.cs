using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class MainWindow
{
    private async void ImportRdpUsers_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "选择 1Remote 导出的连接文件",
            Filter = "1Remote 连接 (*.json)|*.json",
            CheckFileExists = true, AddToRecent = false
        };
        if (picker.ShowDialog(this) != true) return;
        var button = (Button)sender;
        button.IsEnabled = false;
        try
        {
            // Modal windows still pump dispatcher events. Recheck the target set before saving.
            var config = App.Config;
            var existing = config.Accounts.ToArray();
            var snapshot = existing.Select(OneRemoteImport.ConnectionKey).ToArray();
            var rows = await Task.Run(() => OneRemoteImport.Read(picker.FileName, existing));
            if (!IsLoaded || _activePage != "rdp-settings") return;
            if (rows.Count == 0)
            {
                Dialogs.Info("文件中的连接列表为空。", "导入用户");
                return;
            }
            var preview = new OneRemoteImportWindow(rows) { Owner = this };
            if (preview.ShowDialog() != true) return;
            var selected = preview.Selected;
            if (selected.Length == 0) return;
            if (!ReferenceEquals(config, App.Config) ||
                !snapshot.SequenceEqual(config.Accounts.Select(OneRemoteImport.ConnectionKey)))
            {
                Dialogs.Info("预览期间连接列表发生了变化。请重新选择文件，核对要导入的用户。", "导入已取消");
                return;
            }

            int order = Math.Max(config.Accounts.Count, config.Accounts.Select(a => a.SortOrder).DefaultIfEmpty().Max());
            foreach (var account in selected) account.SortOrder = ++order;
            config.Accounts.AddRange(selected);
            try { ConfigStore.SaveConfirmed(config); }
            catch
            {
                foreach (var account in selected) config.Accounts.Remove(account);
                Dialogs.Info("无法保存导入的连接。请检查配置目录是否可写、磁盘空间是否充足。", "导入失败");
                return;
            }

            var visible = selected.Where(a => AccountScope.IsAllowed(a)).ToArray();
            if (visible.Length > 0) OpenRdpUserSettings(visible[0].Id);
            int hidden = selected.Length - visible.Length;
            string result = $"已导入 {selected.Length} 个用户。";
            if (hidden > 0) result += $"其中 {hidden} 个用户因「仅管理挂机账号」设置而隐藏。";
            LogBus.Ok(result);
            if (hidden > 0) Dialogs.Info(result, "导入用户");
        }
        catch (InvalidDataException)
        {
            Dialogs.Info("请选择从 1Remote 导出的 JSON 连接列表。", "无法识别文件");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Dialogs.Info("无法读取文件，请检查文件是否存在、被占用或无权访问。", "导入用户");
        }
        finally { button.IsEnabled = true; }
    }
}
