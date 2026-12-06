namespace SoulLink.Views;

public partial class MainWindow
{
    internal void OpenLanPairing(string accountId)
    {
        NavigateTo("settings");
        SettingsView.ShowLanPairing(accountId);
    }
}
