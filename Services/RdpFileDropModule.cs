namespace SoulLink.Services;

internal static class RdpFileDropModule
{
    internal const string Id = "rdp-file-drop";

    internal static State Current => new(ExperimentalModule.Enabled,
        DesktopPlugins.GetActive(Id) is not (null or CommunityDesktopModule),
        App.Config.Settings.RdpFileDropEnabled);

    internal readonly record struct State(bool ExperimentalEnabled, bool ModuleEnabled, bool PreferenceEnabled)
    {
        internal bool SettingsAvailable => ExperimentalEnabled && ModuleEnabled;
        internal bool Enabled => SettingsAvailable && PreferenceEnabled;
        internal bool ShowRetainedPreference => PreferenceEnabled && !SettingsAvailable;
    }
}
