using System;
using System.Linq;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    internal string? CurrentRdpAccountId => _viewing?.Account.Id ?? _idleTarget?.Account.Id ?? _editing?.Account.Id ?? _rows.FirstOrDefault()?.Account.Id;

    internal (string Id, string Name)[] SettingsAccounts()
    {
        RefreshRdpAccountProjection();
        return _rows.Select(r => (r.Account.Id, r.Account.UserName == r.Account.Caption
            ? r.Account.UserName : r.Account.UserName + " · " + r.Account.Caption)).ToArray();
    }

    internal System.Windows.Controls.Grid DetachAccountEditor()
    {
        ((System.Windows.Controls.Panel)ConfigPanel.Parent).Children.Remove(ConfigPanel);
        EditorPlate.Visibility = System.Windows.Visibility.Collapsed;
        ConfigPage.ColumnDefinitions[0].Width = new System.Windows.GridLength(1, System.Windows.GridUnitType.Star);
        ConfigPage.ColumnDefinitions[1].Width = new System.Windows.GridLength(0);
        return ConfigPanel;
    }

    // Settings opens the exact account editor, not the connection verb or a legacy fallback.
    internal void ShowAccountSettingsForManualRdp(string accountId)
    {
        // Keep the viewed session and native render surface intact when opening its editor.
        var row=_rows.FirstOrDefault(r=>string.Equals(r.Account.Id,accountId,StringComparison.Ordinal) &&
            AccountScope.IsAllowed(r.Account));
        if(row==null)return;
        if (_normalDevRdpEnrollment == null) RefreshSoulLinkRdpModule();
        _editing=row;
        if (_viewing == null) _idleTarget=row;
        _showGeneralSettings=false;
        RebuildUserList();
    }
}
