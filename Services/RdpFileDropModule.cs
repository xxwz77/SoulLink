namespace SoulLink.Services;

internal static class RdpFileDropModule
{
    internal const string Id = "rdp-file-drop";

    internal static State Current => new(
        DesktopPlugins.GetActive(Id) is not (null or CommunityDesktopModule),
        App.Config.Settings.RdpFileDropEnabled);

    internal readonly record struct State(bool SettingsAvailable, bool PreferenceEnabled)
    {
        internal bool Enabled => SettingsAvailable && PreferenceEnabled;
        internal bool ShowRetainedPreference => PreferenceEnabled && !SettingsAvailable;
    }
}
