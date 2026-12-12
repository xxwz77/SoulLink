AccountConfigurationRemovalCheck.Run();
Console.WriteLine("Account configuration removal checks passed.");

namespace SoulLink.Services
{
    internal static class BgiPathResolver
    {
        internal static string Normalize(string path) => path;
    }

    internal static class BgiEditorRuntime
    {
        internal static bool SafeName(string name) => name.Length > 0;
    }

    internal static class ServerEndpoints
    {
        internal static string RouteManifest => "";
    }
}
