using SoulLink.Services;

internal static class EngineUpgradeCheck
{
    private static void Check(bool success, string scenario)
    {
        if (!success) throw new InvalidOperationException(scenario);
        Console.WriteLine("PASS " + scenario);
    }

    public static void Main(string[] paths)
    {
        if (paths is ["--hold-image"])
        {
            Console.WriteLine("READY");
            Console.ReadLine();
            return;
        }
        if (paths.Length is not (2 or 4))
            throw new ArgumentException("Pass the Agent and Broker EXE paths. To verify scheduled helper installation, append the desktop and setup EXE paths.");
        using var scratch = new Scratch();
        string agent = Path.Combine(scratch.Path, EngineComponentVersions.AgentFile);
        string broker = Path.Combine(scratch.Path, "SoulLink.exe");
        string agentMarker = Path.Combine(scratch.Path, "SoulLink.Agent.version");
        File.Copy(paths[0], agent);
        File.Copy(paths[1], broker);
        var newAgent = EngineComponentVersions.AgentRuntimeReportVersion;
        var oldAgent = new Version(1, 0, 25);
        var newBroker = EngineComponentVersions.BrokerRuntimeReportVersion;
        var oldBroker = new Version(3, 3, 42);
        if (paths.Length == 4) CheckScheduledHelper(paths, scratch.Path, newAgent);
        File.WriteAllText(agentMarker, "1.0.99");
        Check(EngineComponentVersions.MeetsMinimum(EngineComponentVersions.Read(agent, EngineComponentVersions.AgentFile), newAgent)
            && EngineComponentVersions.Read(broker, EngineComponentVersions.AgentFile) == null
            && EngineComponentVersions.MeetsMinimum(EngineComponentVersions.Read(broker, EngineComponentVersions.BrokerFile), newBroker),
            "exact PE identities and versions are independent of filenames and sidecar text");
        Check(EngineComponentVersions.Higher(newAgent, oldAgent) == newAgent
            && !EngineComponentVersions.MeetsMinimum(oldAgent, newAgent)
            && !EngineComponentVersions.MeetsMinimum(null, newAgent)
            && EngineComponentVersions.MeetsMinimum(newAgent, newAgent),
            "current client and installed service minimums reject missing and lower versions");

        DateTime started = DateTime.UtcNow;
        File.WriteAllLines(broker + ".runtime.version", ["25", started.Ticks.ToString(), "3.3.42"]);
        Check(EngineComponentVersions.ReadBrokerInstance(broker, 25, started, newBroker) == oldBroker,
            "a newer disk PE cannot supersede the older running Broker report");
        Check(EngineComponentVersions.ReadBrokerInstance(broker, 25, started.AddSeconds(1), newBroker) == null
            && EngineComponentVersions.ReadBrokerInstance(broker, 26, started, newBroker) == null,
            "a report from an earlier Broker instance or reused PID is rejected");
        File.WriteAllLines(broker + ".runtime.version", ["26", started.Ticks.ToString(), "3.3.43"]);
        Check(EngineComponentVersions.ReadBrokerInstance(broker, 26, started, newBroker) == newBroker,
            "replacement readiness uses the version attested by the new Broker instance");
        using (var current = System.Diagnostics.Process.GetCurrentProcess())
        {
            EngineComponentVersions.RecordRunningBroker(broker, newBroker);
            Check(EngineComponentVersions.ReadBrokerInstance(broker, current.Id, current.StartTime.ToUniversalTime(), newBroker) == newBroker,
                "Broker publishes a running report using its current process birth time");
        }
        Check(EngineComponentVersions.ReadLegacyInstance(agent, started.AddDays(-1), oldAgent, newAgent) == null
            && EngineComponentVersions.ReadLegacyInstance(agent, started.AddDays(1), oldAgent, newAgent) == oldAgent
            && EngineComponentVersions.ReadLegacyInstance(agent, started.AddDays(1), newAgent, newAgent) == null,
            "legacy fallback cannot turn a replaced executable into evidence of an upgraded process");
        Check(EngineComponentVersions.ReadAgentInstance(agent, started, "1.0.25") == oldAgent
            && EngineComponentVersions.ReadAgentInstance(agent, started, "1.0.26.0") == newAgent
            && EngineComponentVersions.ReadAgentInstance(agent, started, null) == null,
            "Broker and scheduled relays use the running Agent receipt and reject unknown modern instances");
        Check(EngineComponentVersions.AllAgentsManaged(new[] { 20, 25 }, new[] { 20, 25, 30 })
            && !EngineComponentVersions.AllAgentsManaged(new[] { 20, 25 }, new[] { 20, 30 }),
            "another host or unverified PID blocks a shared Broker restart");

        string pipeName = "SoulLink-EngineUpgradeCheck-" + Guid.NewGuid().ToString("N");
        using (var server = new System.IO.Pipes.NamedPipeServerStream(pipeName,
            System.IO.Pipes.PipeDirection.InOut, maxNumberOfServerInstances: 1))
        using (var reservation = EngineComponentVersions.ReserveBrokerPipe(pipeName, Environment.ProcessId, () => Environment.ProcessId))
        {
            Check(reservation?.IsConnected == true, "the old Broker's single command pipe is reserved with the expected peer PID");
            bool occupied = false;
            using var competing = new System.IO.Pipes.NamedPipeClientStream(".", pipeName);
            try { competing.Connect(200); }
            catch (TimeoutException) { occupied = true; }
            Check(occupied, "the reservation prevents a competing legacy deployment during the last agent check");
        }
        using (var server = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut))
            Check(EngineComponentVersions.ReserveBrokerPipe(pipeName, Environment.ProcessId + 1,
                    () => Environment.ProcessId + 1) == null,
                "an endpoint belonging to a different process cannot authorize the service stop");

        using (var updateLock = EngineComponentVersions.LockComponentUpdate(scratch.Path))
        {
            bool blocked = false;
            try { using var otherUpdate = EngineComponentVersions.LockComponentUpdate(scratch.Path); }
            catch (IOException) { blocked = true; }
            Check(blocked, "a concurrent deployment cannot enter the update lock");
        }
        using (EngineComponentVersions.LockComponentUpdate(scratch.Path)) { }

        string staged = Path.Combine(scratch.Path, "incoming");
        string destination = Path.Combine(scratch.Path, "installed");
        File.WriteAllText(staged, "new");
        File.WriteAllText(destination, "old");
        foreach (bool runningImage in new[] { false, true })
        {
            var transaction = new List<(string Target, string? Backup)>();
            Program.Replace(staged, destination, Guid.NewGuid().ToString("N"), transaction, runningImage);
            Check(File.ReadAllText(destination) == "new", "installer stages the replacement before publishing it");
            Program.Rollback(transaction);
            Check(File.ReadAllText(destination) == "old", "installer restores the last working image after failure");
        }

        string testOutput = AppContext.BaseDirectory;
        foreach (string file in Directory.EnumerateFiles(testOutput))
            File.Copy(file, Path.Combine(scratch.Path, Path.GetFileName(file)), overwrite: true);
        string executable = Path.Combine(scratch.Path, "EngineUpgradeCheck.exe");
        var probeStart = new System.Diagnostics.ProcessStartInfo(executable, "--hold-image")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        using var probe = System.Diagnostics.Process.Start(probeStart) ?? throw new InvalidOperationException("Could not start isolated PE fixture.");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Check(probe.StandardOutput.ReadLineAsync(timeout.Token).GetAwaiter().GetResult() == "READY",
                "isolated probe holds a live executable image");
            var transaction = new List<(string Target, string? Backup)>();
            Program.Replace(staged, executable, Guid.NewGuid().ToString("N"), transaction, moveRunningImage: true);
            Check(!probe.HasExited && File.ReadAllText(executable) == "new",
                "an in-use PE can be staged while preserving its old process through validation");
            Program.Rollback(transaction);
            Check(File.ReadAllBytes(executable).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(testOutput, "EngineUpgradeCheck.exe"))),
                "the original mapped PE is restored in place after a simulated failure");
        }
        finally
        {
            probe.StandardInput.Close();
            if (!probe.WaitForExit(5000)) throw new TimeoutException("Held-image fixture did not exit.");
        }
    }

    private static void CheckScheduledHelper(string[] paths, string scratch, Version version)
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (!new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
        {
            Console.WriteLine("SKIP scheduled helper ACL fixture requires an administrator token for its private TEMP directory.");
            return;
        }

        var admin = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null);
        var users = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null);
        var acl = new System.Security.AccessControl.DirectorySecurity();
        acl.SetOwner(admin);
        acl.SetAccessRuleProtection(true, false);
        foreach (var principal in new[] { admin, users })
            acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(principal,
                principal == admin ? System.Security.AccessControl.FileSystemRights.FullControl : System.Security.AccessControl.FileSystemRights.ReadAndExecute,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
        var protectedParent = new DirectoryInfo(Path.Combine(scratch, "test-program-files"));
        protectedParent.Create(acl);
        var package = Directory.CreateDirectory(Path.Combine(scratch, "desktop-package"));
        var tools = Directory.CreateDirectory(Path.Combine(package.FullName, "tools"));
        string setup = Path.Combine(tools.FullName, "SoulLink.BrokerSetup.exe");
        string packageAgent = Path.Combine(package.FullName, EngineComponentVersions.AgentFile);
        string marker = Path.Combine(package.FullName, ProtectedScheduledHelpers.AgentVersionFile);
        string required = Path.Combine(package.FullName, EngineComponentVersions.AgentRequiredFile);
        File.Copy(paths[0], packageAgent);
        File.Copy(paths[2], Path.Combine(package.FullName, "SoulLink.exe"));
        File.Copy(paths[3], setup);
        File.WriteAllText(marker, version.ToString(3));
        File.WriteAllText(required, version.ToString(3));

        string root = Path.Combine(protectedParent.FullName, "SoulLinkDev");
        string standard = Path.Combine(root, EngineComponentVersions.AgentFile);
        string installed = ProtectedScheduledHelpers.PathFor(root, version);
        Check(ScheduledHelperInstaller.Install(setup, root, version) == 0 &&
            File.ReadAllBytes(installed).AsSpan().SequenceEqual(File.ReadAllBytes(packageAgent)) &&
            ProtectedScheduledHelpers.InstalledCandidates(root).SequenceEqual([installed]) && !File.Exists(standard) &&
            !File.Exists(Path.Combine(root, "SoulLink.exe")),
            "the scheduled installer publishes only a protected versioned helper and never installs the shared service or agent");
        File.WriteAllText(standard, "fixture shared image");
        var installedAt = File.GetLastWriteTimeUtc(installed);
        Check(ScheduledHelperInstaller.Install(setup, root, version) == 0 && File.GetLastWriteTimeUtc(installed) == installedAt &&
            File.ReadAllText(standard) == "fixture shared image", "reusing a valid helper leaves both files alone");

        string untouched = Path.Combine(protectedParent.FullName, "untrusted-package-rejected");
        File.WriteAllText(marker, "9.9.9");
        Check(ScheduledHelperInstaller.Install(setup, untouched, version) == 7 && !Directory.Exists(untouched),
            "a side marker cannot claim a version not carried by the package PE");
        File.WriteAllText(marker, version.ToString(3));
        File.WriteAllText(required, "9.9.9");
        Check(ScheduledHelperInstaller.Install(setup, untouched, version) == 7 && !Directory.Exists(untouched),
            "an agent below the package's required version cannot be installed");
        File.WriteAllText(required, version.ToString(3));
        Check(ScheduledHelperInstaller.Install(setup, untouched, new Version(9, 9, 9)) == 7 && !Directory.Exists(untouched),
            "a forged lower package floor cannot override the installer's compiled minimum");
        using (var writer = new FileStream(packageAgent, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            Check(ScheduledHelperInstaller.Install(setup, untouched, version) == 7 && !Directory.Exists(untouched),
                "the installer refuses a source that cannot be held against concurrent writes");
        File.Copy(paths[1], packageAgent, overwrite: true);
        Check(ScheduledHelperInstaller.Install(setup, untouched, version) == 7 && !Directory.Exists(untouched),
            "an unrelated PE cannot be installed even with the expected name and markers");
        File.Delete(packageAgent);
        File.CreateSymbolicLink(packageAgent, Path.GetFullPath(paths[0]));
        Check(ScheduledHelperInstaller.Install(setup, untouched, version) == 7 && !Directory.Exists(untouched),
            "the source cannot redirect its agent through a reparse point");
        File.Delete(packageAgent);
        File.Copy(paths[0], packageAgent);

        string targetRedirect = Path.Combine(protectedParent.FullName, "target-redirect");
        Directory.CreateSymbolicLink(targetRedirect, root);
        Check(ScheduledHelperInstaller.Install(setup, targetRedirect, version) == 8 && File.GetLastWriteTimeUtc(installed) == installedAt,
            "an existing target reparse point is rejected without altering the protected helper");
        string gatePath = Path.Combine(root, ProtectedScheduledHelpers.AreaName, ".scheduled-helper-install.lock");
        using (var gate = new FileStream(gatePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose))
        {
            bool blocked = false;
            try { _ = ScheduledHelperInstaller.Install(setup, root, version); }
            catch (IOException) { blocked = true; }
            Check(blocked && File.GetLastWriteTimeUtc(installed) == installedAt &&
                File.ReadAllText(standard) == "fixture shared image", "a different helper installation holds the independent lock without touching the shared agent");
        }
        var file = new FileInfo(installed);
        var edited = file.GetAccessControl();
        edited.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(users,
            System.Security.AccessControl.FileSystemRights.WriteData, System.Security.AccessControl.AccessControlType.Allow));
        file.SetAccessControl(edited);
        Check(ScheduledHelperInstaller.Install(setup, root, version) == 8 && File.GetLastWriteTimeUtc(installed) == installedAt &&
            File.ReadAllText(standard) == "fixture shared image", "an existing user-writable helper is rejected without overwriting existing files");
    }

    private sealed class Scratch : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("SoulLink-EngineUpgradeCheck-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
