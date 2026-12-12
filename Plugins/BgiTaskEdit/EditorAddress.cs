using System;
using System.Web;

namespace SoulLink.Plugins.BgiTaskEdit;

internal static class EditorAddress
{
    private static bool IsLocal(Uri uri, int port) =>
        port > 0 && uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1" && uri.Port == port &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    internal static bool IsEditorResource(string address, int port) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && IsLocal(uri, port) &&
        (uri.AbsolutePath is "/api/sessions" or "/api/bgi/editor/status" or "/api/bgi/editor/start" or "/api/bgi/editor/stop" ||
         uri.AbsolutePath == "/taskedit/" && Resolve(address, port) == address ||
         uri.AbsolutePath.StartsWith("/taskedit/static/", StringComparison.Ordinal) ||
         uri.AbsolutePath.StartsWith("/taskedit/api/", StringComparison.Ordinal));

    // Keep account changes inside the editor instead of opening the full web workspace.
    internal static string? Resolve(string address, int port)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            !IsLocal(uri, port) || uri.AbsolutePath != "/taskedit/")
            return null;

        var parameters = HttpUtility.ParseQueryString(uri.Query);
        foreach (var name in parameters.AllKeys)
            if (name is not ("frame" or "account")) return null;
        if (parameters["frame"] is not (null or "1")) return null;
        string suffix = "";
        if (parameters.GetValues("account") is { } accounts)
        {
            if (accounts.Length != 1 || string.IsNullOrWhiteSpace(accounts[0])) return null;
            suffix = "&account=" + Uri.EscapeDataString(accounts[0]);
        }
        return $"http://127.0.0.1:{port}/taskedit/?frame=1{suffix}";
    }
}
