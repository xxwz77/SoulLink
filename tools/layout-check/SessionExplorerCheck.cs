using System.Security.AccessControl;
using System.Security.Principal;
using SoulLink.Relay;

internal static class SessionExplorerCheck
{
    internal static void Run(string scratch)
    {
        CheckMenuLifecycle();
        string folder = Directory.CreateDirectory(Path.Combine(scratch, "Explorer 地址 与 空格")).FullName;
        string file = Path.Combine(folder, "不要执行.cmd");
        File.WriteAllText(file, "exit 91");
        string other = Path.Combine(folder, "另一个文件.txt");
        File.WriteAllText(other, "different physical file");

        string? shown = null;
        bool shownFolder = false;
        bool Show(string path, bool directory)
        {
            shown = path;
            shownFolder = directory;
            return true;
        }

        Check(SessionExplorer.TryNormalizePath(folder + "\\", out var normalized) &&
            string.Equals(normalized, folder, StringComparison.OrdinalIgnoreCase), "ordinary absolute path and Unicode names");
        foreach (string invalid in new[]
        {
            @"C:relative.txt", @"C:\folder\..\file.txt", @"C:\folder\file.txt:stream",
            @"\\nas\root\file.txt", @"\\?\C:\shell.txt", @"\\.\PIPE\private", "file:///C:/example",
            @"C:\Windows\NUL.txt", @"C:\test\COM¹.bin", @"C:\test\x"" -x", @"C:\folder\item?x=y",
        })
            Check(!SessionExplorer.TryNormalizePath(invalid, out _), "reject non-filesystem, device and ambiguous paths");

        var fileProbe = SessionExplorer.CheckDocument(new(file, null), Show);
        Check(fileProbe is { Ok: true, Identity.Length: > 0 } && shown == null, "source probe never invokes the shell");
        Check(!SessionExplorer.CheckDocument(new(other, fileProbe.Identity), Show).Ok && shown == null,
            "receiver rejects a different physical object");
        Check(SessionExplorer.CheckDocument(new(file, fileProbe.Identity), Show).Ok && shown == file && !shownFolder,
            "a command filename is only selected in Explorer");

        var folderProbe = SessionExplorer.CheckDocument(new(folder, null), Show);
        Check(folderProbe is { Ok: true, Identity.Length: > 0 }, "source directory can be listed");
        Check(SessionExplorer.CheckDocument(new(folder, folderProbe.Identity), Show).Ok && shown == folder && shownFolder,
            "a directory is opened as a folder");
        shown = null;
        Check(!SessionExplorer.CheckDocument(new(Path.Combine(folder, "missing"), null), Show).Ok && shown == null,
            "missing address is rejected before shell activation");

        string junctionFile = Path.Combine(scratch, "junction", "数据.txt");
        Check(File.Exists(junctionFile) && !SessionExplorer.CheckDocument(new(junctionFile, null), Show).Ok &&
            shown == null, "directory reparse component is rejected before shell activation");

        using var current = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(current).IsInRole(WindowsBuiltInRole.Administrator))
        {
            string protectedFile = Path.Combine(scratch, "SessionExplorerProtected.txt");
            File.WriteAllText(protectedFile, "private fixture");
            var original = new FileInfo(protectedFile).GetAccessControl();
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var access = new FileSecurity();
            access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            access.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(protectedFile).SetAccessControl(access);
            try
            {
                using var caller = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate |
                    TokenAccessLevels.AssignPrimary | TokenAccessLevels.AdjustDefault);
                using var ordinary = RdpFileDropProtocol.CreateOrdinaryToken(caller.AccessToken, restrictCallerDirectly: true);
                var baseline = SessionExplorer.CheckDocument(new(protectedFile, null), Show);
                Check(baseline is { Ok: true, Identity.Length: > 0 } && shown == null, "elevated fixture can read protected file");
                WindowsIdentity.RunImpersonated(ordinary, () =>
                {
                    Check(SessionExplorer.CheckDocument(new(file, null), Show).Ok, "ordinary token can read an accessible file");
                    Check(!SessionExplorer.CheckDocument(new(protectedFile, null), Show).Ok && shown == null,
                        "source requires ordinary read access");
                    Check(!SessionExplorer.CheckDocument(new(protectedFile, baseline.Identity), Show).Ok && shown == null,
                        "destination cannot locate files readable only by the elevated host");
                });
                Console.WriteLine("Session Explorer test verified ordinary-token authorization on both sides.");
            }
            finally { new FileInfo(protectedFile).SetAccessControl(original); }
        }
        Console.WriteLine("Session Explorer path, physical identity and shell action checks passed.");
    }

    private static void CheckMenuLifecycle()
    {
        const string executable = @"C:\Program Files\SoulLink\SoulLink.Agent.exe";
        string lease = Guid.NewGuid().ToString("N");
        var store = new MenuStore();
        var entries = SessionExplorerMenu.Entries;
        using (SessionExplorerMenu.Register(store, executable, lease))
        {
            Check(store.Items.Count == 3 && entries[0].Argument == "%1" && entries[1].Argument == "%1" &&
                entries[2].Argument == "%V", "file, folder and folder background have separate verbs");
            Check(store.Items[entries[2]].Command ==
                $"\"{executable}\" {SessionExplorer.MenuInvokeArgument} {lease} \"%V.\"",
                "Windows supplies the underlying Explorer directory, with a root-path-safe argument boundary");
            Check(SessionExplorerMenu.TryReadSelection([SessionExplorer.MenuInvokeArgument, lease, @"C:\."],
                out var selected, out var parsedLease) && selected == @"C:\" && parsedLease == lease,
                "the selected drive root is preserved");
            Check(!SessionExplorerMenu.TryReadSelection([SessionExplorer.MenuInvokeArgument, lease, "not-an-Explorer-argument"],
                out _, out _), "invalid native entry argument discarded");
        }
        Check(store.Items.Count == 0, "module disable removes all three owned menu items");
        store.Items[entries[1]] = ("foreign", "other application");
        bool rejected = false;
        try { using var _ = SessionExplorerMenu.Register(store, executable, lease); }
        catch (InvalidOperationException) { rejected = true; }
        Check(rejected && store.Items.Count == 1 && store.Items[entries[1]].Owner == "foreign",
            "partial registration rolls back and does not remove a foreign entry");
    }

    private sealed class MenuStore : SessionExplorerMenu.IMenuStore
    {
        internal Dictionary<SessionExplorerMenu.Entry, (string Owner, string Command)> Items { get; } = [];
        public bool Add(SessionExplorerMenu.Entry entry, string lease, string command) => Items.TryAdd(entry, (lease, command));
        public void Remove(SessionExplorerMenu.Entry entry, string lease)
        {
            if (Items.TryGetValue(entry, out var existing) && existing.Owner == lease) Items.Remove(entry);
        }
    }

    private static void Check(bool success, string description)
    {
        if (!success) throw new InvalidOperationException(description);
    }
}
