using System;
using SoulLink.Plugins.BgiTaskEdit;

const int port = 46883;
const string root = "http://127.0.0.1:46883";
const string page = root + "/taskedit/";
static void Check(bool ok, string test)
{
    if (!ok) throw new InvalidOperationException(test);
}

string account = Uri.EscapeDataString("示例用户 + 日常&练习");
string editor = page + "?frame=1&account=" + account;
Check(EditorAddress.Resolve(page + "?account=" + account, port) == editor, "account switching");
Check(EditorAddress.Resolve(editor, port) == editor, "no redirect loop");
Check(EditorAddress.IsEditorResource(editor, port), "editor page");
Check(EditorAddress.Resolve(page + "?frame=1", port) == page + "?frame=1", "account selector");
foreach (var query in new[] { "?account=", "?account=a&account=b", "?frame=0", "?bgi=path", "?password=x", "#fragment" })
    Check(EditorAddress.Resolve(page + query, port) == null, query);
foreach (var path in new[] { "/taskedit/static/core.js?v=1", "/taskedit/api/onedragons?account=ordinary",
    "/api/sessions", "/api/bgi/editor/status?account=ordinary" })
{
    Check(EditorAddress.IsEditorResource(root + path, port), path);
    Check(EditorAddress.Resolve(root + path, port) == null, "navigation " + path);
}
foreach (string address in new[]
{
    "https://example.org/taskedit/", "http://127.0.0.1:46883@example.org/taskedit/",
    "http://other@127.0.0.1:46883/taskedit/", "http://127.0.0.1:46884/taskedit/",
    "file:///taskedit/", "javascript:alert(1)", root + "/taskedit/rebind", root + "/api/sessions-other",
    root + "/taskedit/api/../../api/login", root + "/api/bgi/editor-other", root + "/taskedit/health",
    root + "/api/bgi/editor/other", page + "?bgi=other"
})
{
    Check(!EditorAddress.IsEditorResource(address, port), "credentials " + address);
    Check(EditorAddress.Resolve(address, port) == null, "navigation " + address);
}
Console.WriteLine("PASS BGI task editor navigation, account encoding and local request boundaries");
