using System;
using System.Linq;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    // Settings opens the exact account editor, not the connection verb or a legacy fallback.
    internal void ShowAccountSettingsForManualRdp(string accountId)
    {
        ShowConfigPage();
        var row=_rows.FirstOrDefault(r=>string.Equals(r.Account.Id,accountId,StringComparison.Ordinal) &&
            AccountScope.IsAllowed(r.Account));
        if(row==null)return;
        _editing=row;
        _showGeneralSettings=false;
        RebuildUserList();
    }
}
