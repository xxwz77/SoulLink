using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using SoulLink.Services;

namespace SoulLink.Relay;

internal static class BgiSessionLaunch
{
    internal const string Command = "sessionBgiLaunch";
    internal const string RunAsCommand = "sessionBgiLaunchRunAsV1";
    internal const string HelperArgument = "--session-bgi-launch";
    internal const string RunAsHelperArgument = "--session-bgi-launch-runas-v1";
    internal const string ScheduledBootstrapArgument = "--session-bgi-scheduled-bootstrap-v1";
    internal const string Unavailable = "目标 Windows 会话或已验证的会话代理不可用。";
    internal const string Unknown = "未确认 BetterGI 是否已启动。请先检查目标会话和 Windows 授权提示，再决定是否重试。";
    private const string ExplorerUnknown = "未确认资源管理器是否已收到 BetterGI 启动请求。请先检查目标会话和 Windows 授权提示。";
    internal const string Unsupported = "目标会话代理不支持 BetterGI 直启。请更新开发版会话代理并重新连接。";
    internal const string RunAsUnsupported = "目标会话代理不支持 Windows 管理员快捷方式启动。请更新会话代理。";
    private const int PermissionChangedBeforeStart = -1;
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    internal sealed record Bootstrap(string Key, SessionExplorer.Binding Session, string Nonce, bool RunAsAdmin = false);
    internal sealed record Request(SessionExplorer.Binding Session, string Exe, string Group, bool RunAsAdmin = false,
        bool BringToForeground = false, bool UseExplorer = false);
    internal sealed record Reply(bool Ok, string Message, int Pid = 0, bool ElevatedByConsent = false, string ManifestLevel = "",
        bool UsedDesktopAdministrator = false, bool? ForegroundConfirmed = null)
    {
        public string? ForegroundDiagnostic { get; init; }
        public bool ExplorerSubmitted { get; init; }
    }

    internal static bool TryGroup(string? arguments, out string group)
    {
        group = "";
        if (string.IsNullOrWhiteSpace(arguments)) return true;
        if (arguments.Length > 256 ||
            !BgiTaskArguments.TryParseNamedTask(arguments, out var dragon, out var groups) ||
            dragon != null || groups.Length != 1 || !ValidGroup(groups[0]))
            return false;
        group = groups[0];
        return true;
    }

    private static bool ValidGroup(string? group) => group is { Length: > 0 and <= 128 } &&
        group == group.Trim() && group[0] != '-' &&
        RdpFileDropProtocol.IsSafeName(group) && !group.Any(char.IsControl);

    internal static bool TryExecutable(string? path, out string exe)
    {
        exe = "";
        if (!SessionExplorer.TryNormalizePath(path?.Trim().Trim('"'), out var candidate) ||
            !Path.GetFileName(candidate).Equals("BetterGI.exe", StringComparison.OrdinalIgnoreCase))
            return false;
        exe = candidate;
        return true;
    }

    internal static bool IsHelperImage(string? path) =>
        string.Equals(Path.GetFileName(path), "SoulLink.Agent.exe", StringComparison.OrdinalIgnoreCase);

    internal static string RelayCommand(bool runAsAdmin) => runAsAdmin ? RunAsCommand : Command;
    private static string HelperMode(bool runAsAdmin) => runAsAdmin ? RunAsHelperArgument : HelperArgument;

    internal static uint StartHelper(string helper, Bootstrap request, uint hostPid, string? deploymentNonce)
        => StartDesktopSidecar(helper, request, hostPid, deploymentNonce is { Length: 32 } && deploymentNonce == request.Nonce);

    private static uint StartDesktopSidecar(string helper, Bootstrap request, uint hostPid, bool trustedBootstrap)
    {
        using var current = Process.GetCurrentProcess();
        int currentSession = current.SessionId;
        if (!IsHelperImage(helper) || hostPid == 0 || !Guid.TryParseExact(request.Key, "N", out _) ||
            request.Session?.SessionId != currentSession ||
            !AgentSecurity.InputDesktopReady(currentSession) || SessionExplorer.Inspect(currentSession) != request.Session)
            return 0;

        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User?.Value != request.Session.OwnerSid || identity.IsSystem) return 0;
        string mode = HelperMode(request.RunAsAdmin);
        if (!SessionExplorer.IsOrdinary(identity))
        {
            if (!trustedBootstrap) return 0;
            if (!request.RunAsAdmin || !MatchesDesktopAdministrator(request.Session, identity))
                return SessionExplorer.StartDesktopHelper(helper, request.Key, request.Session, hostPid, mode,
                    useDesktopEnvironment: true);
        }

        var info = new ProcessStartInfo(helper) { WorkingDirectory = Path.GetDirectoryName(helper), UseShellExecute = false };
        foreach (string name in info.Environment.Keys.Where(name => name.StartsWith("SOULLINK_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(name);
        info.ArgumentList.Add(mode);
        info.ArgumentList.Add(request.Key);
        info.ArgumentList.Add(hostPid.ToString(CultureInfo.InvariantCulture));
        using var started = Process.Start(info);
        return (uint)(started?.Id ?? 0);
    }

    internal static uint StartHelperFromMain(string helper, Bootstrap request)
        => StartDesktopSidecar(helper, request, (uint)Environment.ProcessId, trustedBootstrap: true);

    internal static int RunScheduledBootstrap(string[] args)
    {
        if (args.Length != 4 || !Guid.TryParseExact(args[1], "N", out var key) ||
            !uint.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out uint host) || host == 0 ||
            args[3] is not ("0" or "1") || Environment.ProcessPath is not { } helper || !IsHelperImage(helper))
            return 2;

        string? directory = Path.GetDirectoryName(helper);
        string fixedRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "SoulLinkDev", "development-helpers");
        if (directory == null || !string.Equals(Path.GetDirectoryName(directory), fixedRoot, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(directory).StartsWith("bgi-", StringComparison.OrdinalIgnoreCase))
            return 5;

        using var current = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        if (SessionExplorer.Inspect(current.SessionId) is not { } binding || binding.OwnerSid != identity.User?.Value ||
            identity.IsSystem || !AgentSecurity.InputDesktopReady(current.SessionId))
            return 5;

        using var pipe = SessionExplorer.OpenPipe("SoulLink_BgiHelperBootstrap_" + key.ToString("N"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try
        {
            pipe.Connect(4000);
            if (!BgiQueuePipe.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint peer) || peer != host) return 5;
            var bootstrap = new Bootstrap(key.ToString("N"), binding, "", args[3] == "1");
            uint child = StartDesktopSidecar(helper, bootstrap, host, trustedBootstrap: true);
            BgiQueuePipe.WriteAsync(pipe, child, deadline.Token).GetAwaiter().GetResult();
            return BgiQueuePipe.ReadAsync<bool>(pipe, deadline.Token).GetAwaiter().GetResult() && child > 0 ? 0 : 5;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or
            OperationCanceledException or JsonException or Win32Exception)
        {
            return 5;
        }
    }

    internal static async Task<Reply> RequestAsync(Request request, string nonce,
        Func<Bootstrap, CancellationToken, Task<uint>> start, Func<bool> authorized, CancellationToken ct)
    {
        if (request.UseExplorer && (!request.RunAsAdmin || !request.BringToForeground))
            return new(false, Unavailable);
        string key = Guid.NewGuid().ToString("N");
        bool dispatchStarted = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // A foreground request may wait briefly for the GUI window after the launch returns.
        deadline.CancelAfter(TimeSpan.FromSeconds(request.BringToForeground ? 72 : 60));
        try
        {
            using var pipe = SessionExplorer.CreatePipe(PipeName(key), request.Session.OwnerSid);
            if (!authorized()) return new(false, Unavailable);
            uint child = await start(new(key, request.Session, nonce, request.RunAsAdmin), deadline.Token).ConfigureAwait(false);
            if (child == 0) return new(false, Unavailable);
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            connect.CancelAfter(TimeSpan.FromSeconds(6));
            await pipe.WaitForConnectionAsync(connect.Token).ConfigureAwait(false);
            if (!BgiQueuePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint peer) || peer != child ||
                !authorized() || SessionExplorer.Inspect(request.Session.SessionId) != request.Session)
                return new(false, Unavailable);

            // A failed send may have reached the helper. This request has a single attempt and is never replayed.
            dispatchStarted = true;
            await BgiQueuePipe.WriteAsync(pipe, request, deadline.Token).ConfigureAwait(false);
            var reply = await BgiQueuePipe.ReadAsync<Reply>(pipe, deadline.Token).ConfigureAwait(false);
            if (request.UseExplorer)
                return reply.Ok && (!reply.ExplorerSubmitted || reply.Pid <= 0 || reply.ForegroundConfirmed != true)
                    ? new(false, SessionProgramLaunch.BgiForegroundFailure) : reply;
            if (reply.ExplorerSubmitted) return new(false, Unknown);
            bool wrongMode = request.RunAsAdmin ? !reply.ElevatedByConsent && !reply.UsedDesktopAdministrator
                : reply.UsedDesktopAdministrator;
            return reply.Ok && (reply.Pid <= 0 || wrongMode || reply.ForegroundConfirmed != true)
                ? new(false, Unknown) : reply;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or
            OperationCanceledException or ArgumentException or InvalidOperationException or JsonException)
        {
            return new(false, dispatchStarted ? (request.UseExplorer ? ExplorerUnknown : Unknown) : Unavailable);
        }
    }

    internal static int RunHelper(string[] args)
    {
        if (args.Length != 3 || !Guid.TryParseExact(args[1], "N", out var key) ||
            !uint.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out uint host) || host == 0)
            return 2;

        using var current = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        if (SessionExplorer.Inspect(current.SessionId) is not { } binding || binding.OwnerSid != identity.User?.Value) return 5;
        bool ordinary = SessionExplorer.IsOrdinary(identity);
        bool desktopAdministrator = !ordinary && args[0] == RunAsHelperArgument &&
            MatchesDesktopAdministrator(binding, identity);
        if (!desktopAdministrator && !ordinary) return 5;

        using var pipe = SessionExplorer.OpenPipe(PipeName(key.ToString("N")));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            pipe.Connect(4000);
            if (!BgiQueuePipe.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint peer) || peer != host)
                return 5;
            var request = BgiQueuePipe.ReadAsync<Request>(pipe, deadline.Token).GetAwaiter().GetResult();
            if (args[0] != HelperMode(request.RunAsAdmin))
            {
                BgiQueuePipe.WriteAsync(pipe, new Reply(false, RunAsUnsupported), deadline.Token).GetAwaiter().GetResult();
                return 5;
            }
            bool Authorized() => !deadline.IsCancellationRequested && binding == request.Session &&
                SessionExplorer.Inspect(binding.SessionId) == binding && AgentSecurity.InputDesktopReady(binding.SessionId) &&
                (!desktopAdministrator || MatchesDesktopAdministrator(binding, identity));
            LaunchForeground.Outcome foreground = default;
            var reply = ExecuteCore(request with { BringToForeground = true }, Authorized, HasBetterGi, CanRequestConsent,
                (exe, group, consent) => StartProgram(exe, group, consent, binding, desktopAdministrator,
                    true, Authorized, deadline.Token, out foreground), desktopAdministrator,
                (exe, group, consent) =>
                {
                    var explorer = SessionProgramLaunch.StartBgiThroughExplorer(exe,
                        group.Length == 0 ? "" : "--startGroups " + BgiTaskArguments.QuoteName(group),
                        Path.GetDirectoryName(exe)!, binding, consent, Authorized,
                        shellPid => MatchesExplorerSession(shellPid, binding, identity.AccessToken, desktopAdministrator),
                        () => CanRequestConsent() ? SessionProgramLaunch.ConsentCheck.Allowed : SessionProgramLaunch.ConsentCheck.UnverifiedSession,
                        deadline.Token);
                    return new Reply(explorer.Ok, explorer.Message, explorer.Pid, ForegroundConfirmed: explorer.BgiForegroundConfirmed)
                    {
                        ExplorerSubmitted = explorer.BgiForegroundConfirmed.HasValue
                    };
                });
            if (!request.UseExplorer && reply.Ok)
            {
                reply = reply with
                {
                    Ok = foreground.Confirmed,
                    ForegroundConfirmed = foreground.Confirmed,
                    ForegroundDiagnostic = foreground.Diagnostic,
                    Message = foreground.Confirmed ? SessionProgramLaunch.BgiForegroundSuccess
                        : SessionProgramLaunch.BgiForegroundFailure + foreground.Diagnostic
                };
            }
            using var response = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            BgiQueuePipe.WriteAsync(pipe, reply, response.Token).GetAwaiter().GetResult();
            return reply.Ok ? 0 : 5;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or
            OperationCanceledException or JsonException)
        {
            return 5;
        }
    }

    internal static Reply Execute(Request request, Func<bool> authorized, Func<int, bool> alreadyRunning, Func<bool> canRequestConsent,
        Func<string, string, bool, int> start, bool desktopAdministrator = false)
        => ExecuteCore(request, authorized, alreadyRunning, canRequestConsent, start, desktopAdministrator, null);

    private static Reply ExecuteCore(Request request, Func<bool> authorized, Func<int, bool> alreadyRunning,
        Func<bool> canRequestConsent, Func<string, string, bool, int> start, bool desktopAdministrator,
        Func<string, string, bool, Reply>? submitExplorer)
    {
        if (request.Session == null || (desktopAdministrator && !request.RunAsAdmin) || !authorized()) return new(false, Unavailable);
        if (request.UseExplorer && (!request.RunAsAdmin || !request.BringToForeground || submitExplorer == null))
            return new(false, Unavailable);
        if (!TryExecutable(request.Exe, out var exe) || (request.Group != "" && !ValidGroup(request.Group)))
            return new(false, "仅支持打开本机已绑定的 BetterGI 或启动一个有效的配置组。");

        string manifestLevel = "";
        try
        {
            if (!RdpFileDropProtocol.IsLocalDrive(Path.GetPathRoot(exe)!))
                return new(false, "BetterGI 必须位于本机磁盘。");
            using var image = OpenLocalFile(exe);
            manifestLevel = ReadManifestLevel(exe);
            if (request.Group.Length > 0)
            {
                string groupPath = Path.Combine(Path.GetDirectoryName(exe)!, "User", "ScriptGroup", request.Group + ".json");
                string actualGroup = BgiInstallation.ResolveFile(groupPath);
                using var group = OpenLocalFile(actualGroup);
                if (!string.Equals(actualGroup, BgiInstallation.ResolveFile(groupPath), StringComparison.OrdinalIgnoreCase))
                    return new(false, "配置组映射已变化，请重新启动。");
                using var json = JsonDocument.Parse(group, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
                if (json.RootElement.ValueKind != JsonValueKind.Object ||
                    json.RootElement.EnumerateObject().Where(property => property.Name.Equals("name", StringComparison.OrdinalIgnoreCase))
                        .Select(property => property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null)
                        .Take(2).ToArray() is not [var configured] || configured != request.Group)
                    return new(false, "BetterGI 配置组文件中的名称与快捷动作不一致。");
            }

            if (alreadyRunning(request.Session.SessionId))
                return new(false, "该会话已有 BetterGI 进程。请在目标会话结束现有实例后，再测试直接启动。");
            if (!authorized()) return new(false, Unavailable);
            if (request.RunAsAdmin) return RequestConsent();
            try
            {
                return Started(start(exe, request.Group, false), false);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 740)
            {
                // ERROR_ELEVATION_REQUIRED means Windows did not create the process. Only the
                // interactive Windows consent dialog can authorize this second, distinct operation.
                return RequestConsent();
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new(false, "目标会话未批准 Windows 管理员授权，BetterGI 未启动。", ManifestLevel: manifestLevel);
        }
        catch (Win32Exception ex)
        {
            return new(false, "Windows 拒绝启动 BetterGI（错误 " + ex.NativeErrorCode + "）。", ManifestLevel: manifestLevel);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(false, "目标 Windows 用户无法读取 BetterGI 或对应的本机配置组。");
        }
        catch (JsonException)
        {
            return new(false, "BetterGI 配置组文件无效。");
        }

        Reply RequestConsent()
        {
            if (!desktopAdministrator && !canRequestConsent())
                return new(false, "目标 Windows 会话无法提供本账号的 UAC 同意提示。请在该会话从资源管理器打开管理员快捷方式。",
                    ManifestLevel: manifestLevel);
            if (!authorized()) return new(false, Unavailable);
            if (request.UseExplorer)
                return submitExplorer!(exe, request.Group, !desktopAdministrator) with { ManifestLevel = manifestLevel };
            return Started(start(exe, request.Group, true), true);
        }

        Reply Started(int pid, bool elevated)
        {
            if (pid == PermissionChangedBeforeStart) return new(false, Unavailable, ManifestLevel: manifestLevel);
            if (pid <= 0) return new(false, Unknown, ManifestLevel: manifestLevel);
            string message = desktopAdministrator ? "已用目标桌面现有管理员权限创建 BetterGI 进程。"
                : elevated ? "Windows 授权后已创建 BetterGI 进程。" : "已在目标 Windows 会话创建 BetterGI 进程。";
            return new(true, message, pid, elevated && !desktopAdministrator, manifestLevel, desktopAdministrator);
        }
    }

    internal static string ReadManifestLevel(string path)
    {
        // Map PE resources as data only; inspecting the manifest never loads or executes the program.
        const uint asDataFile = 0x2, asImageResource = 0x20;
        nint image = LoadLibraryExW(path, IntPtr.Zero, asDataFile | asImageResource);
        if (image == 0) return "";
        try
        {
            nint resource = FindResourceW(image, (nint)1, (nint)24);
            if (resource == 0) return "";
            uint size = SizeofResource(image, resource);
            if (size is 0 or > 65536) return "";
            nint bytes = LockResource(LoadResource(image, resource));
            if (bytes == 0) return "";
            byte[] data = new byte[size];
            Marshal.Copy(bytes, data, 0, data.Length);
            using var stream = new MemoryStream(data, writable: false);
            using var xml = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            while (xml.Read())
            {
                if (xml.NodeType != XmlNodeType.Element || xml.LocalName != "requestedExecutionLevel") continue;
                string? level = xml.GetAttribute("level");
                return level is "asInvoker" or "highestAvailable" or "requireAdministrator" ? level : "";
            }
        }
        catch (XmlException) { }
        finally { FreeLibrary(image); }
        return "";
    }

    private static FileStream OpenLocalFile(string path)
    {
        for (string? part = path; part != null; part = Path.GetDirectoryName(part))
            if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("拒绝经由重解析点启动 BetterGI。");
        return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private static bool HasBetterGi(int session)
    {
        var candidates = Process.GetProcessesByName("BetterGI");
        try { return candidates.Any(process => process.SessionId == session && !process.HasExited); }
        finally { foreach (var process in candidates) process.Dispose(); }
    }

    private static bool CanRequestConsent()
    {
        using var identity = WindowsIdentity.GetCurrent();
        const int tokenElevationType = 18, limitedToken = 3;
        if (!GetTokenInformation(identity.AccessToken, tokenElevationType, out int type, sizeof(int), out _) ||
            type != limitedToken) return false;
        using var policy = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System");
        // Allow only administrator consent for this split-token user. Credential prompts can
        // run as a different account, and silent elevation would have no approval.
        return policy?.GetValue("EnableLUA") is 1 && policy.GetValue("ConsentPromptBehaviorAdmin") is 2 or 4 or 5;
    }

    private static bool UacDisabled()
    {
        using var policy = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System");
        return policy?.GetValue("EnableLUA") is 0;
    }

    internal static bool MatchesFullAdministratorProcess(uint pid, SessionExplorer.Binding session)
        => UacDisabled() && SessionExplorer.Inspect(session.SessionId) == session &&
            ReadFullAdministratorLogon(pid, session, out _);

    private static bool MatchesDesktopAdministrator(SessionExplorer.Binding session, WindowsIdentity identity)
        => UacDisabled() && ReadFullAdministratorLogon(identity.AccessToken, session, out long sourceLogon) &&
            ReadShellAdministratorLogon(session, out long shellLogon) && sourceLogon == shellLogon;

    private static bool ReadShellAdministratorLogon(SessionExplorer.Binding session, out long logon)
    {
        logon = 0;
        nint shell = GetShellWindow();
        return shell != 0 && GetWindowThreadProcessId(shell, out uint shellPid) != 0 &&
            ReadFullAdministratorLogon(shellPid, session, out logon);
    }

    private static bool MatchesExplorerSession(uint pid, SessionExplorer.Binding session, SafeAccessTokenHandle helperToken,
        bool desktopAdministrator)
    {
        const uint processQuery = 0x1000, tokenQuery = 8;
        const int tokenSessionId = 12, tokenElevationType = 18, tokenStatistics = 10, limitedToken = 3;
        using var process = OpenProcess(processQuery, false, pid);
        if (process.IsInvalid) return false;
        var image = new StringBuilder(32768);
        int imageLength = image.Capacity;
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (windows.Length == 0 || !QueryFullProcessImageNameW(process, 0, image, ref imageLength) ||
            !string.Equals(image.ToString(), Path.Combine(windows, "explorer.exe"), StringComparison.OrdinalIgnoreCase) ||
            !OpenProcessToken(process, tokenQuery, out var token))
            return false;
        using (token)
        {
            if (desktopAdministrator)
                return UacDisabled() && ReadFullAdministratorLogon(token, session, out long shellLogon) &&
                    ReadFullAdministratorLogon(helperToken, session, out long adminLogon) && shellLogon == adminLogon;

            if (!GetTokenInformation(token, tokenSessionId, out int shellSession, sizeof(int), out _) || shellSession != session.SessionId ||
                !GetTokenInformation(token, tokenElevationType, out int type, sizeof(int), out _) || type != limitedToken || IsTokenRestricted(token) ||
                !GetTokenStatistics(token, tokenStatistics, out var shellStats, Marshal.SizeOf<TokenStatistics>(), out _) ||
                !GetTokenStatistics(helperToken, tokenStatistics, out var helperStats, Marshal.SizeOf<TokenStatistics>(), out _) ||
                shellStats.AuthenticationId == 0 || shellStats.AuthenticationId != helperStats.AuthenticationId)
                return false;

            using var shellIdentity = new WindowsIdentity(token.DangerousGetHandle());
            return shellIdentity.User?.Value == session.OwnerSid && SessionExplorer.IsOrdinary(shellIdentity);
        }
    }

    private static bool ReadFullAdministratorLogon(uint pid, SessionExplorer.Binding session, out long logon)
    {
        const uint processQuery = 0x1000, tokenQuery = 8;
        logon = 0;
        using var process = OpenProcess(processQuery, false, pid);
        if (process.IsInvalid || !OpenProcessToken(process, tokenQuery, out var token)) return false;
        using (token) return ReadFullAdministratorLogon(token, session, out logon);
    }

    private static bool ReadFullAdministratorLogon(SafeAccessTokenHandle token, SessionExplorer.Binding session, out long logon)
    {
        const int tokenSessionId = 12, tokenElevationType = 18, tokenElevation = 20, tokenStatistics = 10, defaultToken = 1;
        logon = 0;
        if (!GetTokenInformation(token, tokenSessionId, out int sessionId, sizeof(int), out _) || sessionId != session.SessionId ||
            !GetTokenInformation(token, tokenElevationType, out int kind, sizeof(int), out _) || kind != defaultToken ||
            !GetTokenInformation(token, tokenElevation, out int elevated, sizeof(int), out _) || elevated != 1 || IsTokenRestricted(token) ||
            !GetTokenStatistics(token, tokenStatistics, out var stats, Marshal.SizeOf<TokenStatistics>(), out _))
            return false;

        using var identity = new WindowsIdentity(token.DangerousGetHandle());
        if (identity.IsSystem || identity.User?.Value != session.OwnerSid || stats.AuthenticationId == 0 ||
            identity.Groups?.Contains(Administrators) != true) return false;
        logon = stats.AuthenticationId;
        return true;
    }

    private static ProcessStartInfo CreateStartInfo(string exe, string group, bool consent)
    {
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe),
            UseShellExecute = consent,
            CreateNoWindow = !consent
        };
        if (consent) start.Verb = "runas";
        if (group.Length > 0)
        {
            start.ArgumentList.Add("--startGroups");
            start.ArgumentList.Add(group);
        }
        return start;
    }

    private static int StartProgram(string exe, string group, bool consent, SessionExplorer.Binding session,
        bool desktopAdministrator, bool bringToForeground, Func<bool> authorize, CancellationToken ct,
        out LaunchForeground.Outcome foreground)
    {
        foreground = default;
        LaunchForeground.DesktopSnapshot? desktop = null;
        if (bringToForeground)
        {
            desktop = LaunchForeground.CaptureDesktop(session.SessionId, session.OwnerSid, out string diagnostic);
            foreground = new(false, diagnostic);
            if (desktop == null || !authorize()) return PermissionChangedBeforeStart;
        }
        using var process = Process.Start(CreateStartInfo(exe, group, consent));
        if (process == null) return 0;
        if (consent && !MatchesConsentLaunch(process, session, desktopAdministrator)) return 0;
        if (desktop != null)
            foreground = LaunchForeground.ActivateNewProcess(process, desktop, ct, authorize);
        return process.Id;
    }

    private static bool MatchesConsentLaunch(Process process, SessionExplorer.Binding session, bool desktopAdministrator)
    {
        try
        {
            if (desktopAdministrator)
                return UacDisabled() && ReadFullAdministratorLogon((uint)process.Id, session, out long childLogon) &&
                    ReadShellAdministratorLogon(session, out long shellLogon) && childLogon == shellLogon;

            const uint tokenQuery = 8;
            if (process.SessionId != session.SessionId || !OpenProcessToken(process.SafeHandle, tokenQuery, out var token))
                return false;
            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
                return identity.User?.Value == session.OwnerSid && identity.Groups?.Contains(Administrators) == true &&
                    !IsTokenRestricted(token);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static string PipeName(string key) => "SoulLink_BgiSessionLaunch_" + key;

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int value, int length, out int required);

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenStatistics
    {
        public long TokenId, AuthenticationId, ExpirationTime;
        public int TokenType, ImpersonationLevel;
        public uint DynamicCharged, DynamicAvailable, GroupCount, PrivilegeCount;
        public long ModifiedId;
    }

    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    private static extern bool GetTokenStatistics(SafeAccessTokenHandle token, int kind, out TokenStatistics value, int length, out int required);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll")]
    private static extern bool IsTokenRestricted(SafeAccessTokenHandle token);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder image, ref int length);

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint pid);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint LoadLibraryExW(string path, nint file, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint FindResourceW(nint image, nint name, nint type);

    [DllImport("kernel32.dll")]
    private static extern uint SizeofResource(nint image, nint resource);

    [DllImport("kernel32.dll")]
    private static extern nint LoadResource(nint image, nint resource);

    [DllImport("kernel32.dll")]
    private static extern nint LockResource(nint data);

    [DllImport("kernel32.dll")]
    private static extern bool FreeLibrary(nint image);
}
