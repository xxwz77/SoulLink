using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Core;
using SoulLink.Models;

namespace SoulLink.Services;

/// <summary>A computer's paired accounts. The desktop sends actions only in response to an authenticated agent poll.</summary>
internal static class LanAgentHost
{
    internal const string FolderName = "手动代理";
    internal const string PairingFile = "局域网配对.json";
    private static readonly object ListenerLock = new();
    private static readonly ConcurrentDictionary<string, Channel> Channels = new(StringComparer.Ordinal);
    private static LanAgentListener? listener;
    internal static string ListenFailure { get; private set; } = "";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private sealed record Command(string Id, string Action, string Exe, string Arguments, string? RdpHost = null,
        string? WindowsUser = null, string? LaunchMode = null, bool RequireBgiForeground = false);
    private sealed class Pending(Command command, Func<bool> authorized)
    {
        internal readonly Command Command = command;
        internal readonly Func<bool> Authorized = authorized;
        internal readonly TaskCompletionSource<ExecResult> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Claimed;
        internal bool Confirmed;
    }
    private sealed class Channel(Account account, string binding)
    {
        internal readonly Account Account = account;
        internal readonly string Binding = binding;
        internal long LastPoll;
        internal long LastSelfLogoffPoll;
        internal long LastBgiForegroundPoll;
        internal long LastCheckUtcTicks;
        internal Pending? Pending;
        internal TaskCompletionSource Wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static Account? FindAccount(string id) =>
        App.Config?.Accounts?.FirstOrDefault(a => a != null && a.Id == id);

    internal static bool IsPaired(string accountId) => !string.IsNullOrEmpty(FindAccount(accountId)?.LanAgentBinding);

    internal static bool CanEditPairedEndpoint(Account account, string host, string login)
        => account.LanAgentBinding is not { Length: 64 } ||
            (string.Equals(RdpSessionOperation.NormalizeHost(account.RdpHost), RdpSessionOperation.NormalizeHost(host), StringComparison.OrdinalIgnoreCase)
                && string.Equals(account.EffectiveRdpUserName.Trim(), login.Trim(), StringComparison.OrdinalIgnoreCase));

    internal static void AccountRemoved(Account account)
    {
        if (account.LanAgentBinding is not { Length: 64 }) return;
        lock (ListenerLock)
        {
            if (Channels.TryGetValue(account.Id, out var channel) && ReferenceEquals(channel.Account, account))
                Disconnect(account.Id);
            if (!App.Config.Accounts.Any(candidate => candidate?.LanAgentBinding?.Length == 64)) Stop();
        }
        AgentSync.RequestRecheck("局域网代理账号已移除");
    }
    internal static bool Online(string accountId)
    {
        return Channels.TryGetValue(accountId, out var c) && IsCurrent(c) && IsOnline(c);
    }

    private static bool IsOnline(Channel channel)
        => Volatile.Read(ref channel.LastPoll) is var last && last != 0 && Environment.TickCount64 - last < 45_000;

    private static bool IsCurrent(Channel channel)
        => ReferenceEquals(FindAccount(channel.Account.Id), channel.Account)
            && channel.Account.LanAgentBinding == channel.Binding && AccountScope.IsAllowed(channel.Account)
            && Channels.TryGetValue(channel.Account.Id, out var current) && ReferenceEquals(current, channel);

    // A UDP connect chooses the local route without starting RDP or sending application data.
    internal static string SuggestAddress(string? rdpHost)
    {
        if (IPAddress.TryParse(rdpHost, out var target) && LanAgentListener.IsLanAddress(target) && !IPAddress.IsLoopback(target))
        {
            try
            {
                using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                probe.Connect(target, 3389);
                if (probe.LocalEndPoint is IPEndPoint local && LanAgentListener.IsLanAddress(local.Address))
                    return local.Address.ToString();
            }
            catch (SocketException) { }
        }
        return WebServer.LocalIp();
    }

    internal static bool NoteCheck(Account account, string token)
    {
        if (AuthenticatedChannel(account, token, create: true) is not { } channel) return false;
        lock (channel)
        {
            if (!IsCurrent(channel)) return false;
            Volatile.Write(ref channel.LastCheckUtcTicks, DateTime.UtcNow.Ticks);
            return true;
        }
    }

    internal static string CheckTime(string id) =>
        Channels.TryGetValue(id, out var c) && IsCurrent(c) && Volatile.Read(ref c.LastCheckUtcTicks) is var ticks && ticks > 0
            ? " 最近一次配对检测：" + new DateTime(ticks, DateTimeKind.Utc).ToLocalTime().ToString("MM-dd HH:mm:ss") + "。" : "";

    internal static void StartConfigured()
    {
        var cfg = App.Config;
        if (!cfg.Accounts.Any(a => a?.LanAgentBinding?.Length == 64)) return;
        try { lock (ListenerLock) EnsureListener(cfg.Settings.LanAgentListenAddress, cfg.Settings.LanAgentPort); }
        catch (Exception ex) { ListenFailure = ex.Message; LogBus.Warn("局域网代理监听未启动", ex.Message); }
    }

    private static LanAgentListener EnsureListener(string address, int port)
    {
        if (!IPAddress.TryParse(address, out var ip) || !LanAgentListener.IsLanAddress(ip) || port is < 1024 or > 65535)
            throw new ArgumentException("请选择控制端的局域网 IPv4 地址和 1024 至 65535 的端口。");
        if (listener != null)
        {
            if (!listener.Endpoint.Equals(new IPEndPoint(ip, port)))
                throw new InvalidOperationException("其他配对账号正在使用当前监听地址。更换地址前请先解除已有配对。");
            return listener;
        }
        var settings = App.Config.Settings;
        X509Certificate2 certificate;
        if (!string.IsNullOrEmpty(settings.LanAgentCertificateCipher) && settings.LanAgentListenAddress == address)
        {
            var pfx = SecretBox.Unprotect(settings.LanAgentCertificateCipher);
            certificate = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(pfx), null, X509KeyStorageFlags.UserKeySet);
        }
        else
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=SoulLink LAN", key, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(ip);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
            var bytes = created.Export(X509ContentType.Pfx);
            settings.LanAgentCertificateCipher = SecretBox.Protect(Convert.ToBase64String(bytes));
            if (string.IsNullOrEmpty(settings.LanAgentCertificateCipher)) throw new IOException("无法保存本机配对证书。");
            certificate = X509CertificateLoader.LoadPkcs12(bytes, null, X509KeyStorageFlags.UserKeySet);
        }
        try
        {
            listener = new LanAgentListener(new IPEndPoint(ip, port), certificate);
            ListenFailure = "";
            return listener;
        }
        catch { certificate.Dispose(); throw; }
    }

    internal static void ExportPairing(Account account, string address, int port, string logDirectory,
        string[] allowedPrograms, string destination)
    {
        if (!ReferenceEquals(FindAccount(account.Id), account) ||
            string.IsNullOrWhiteSpace(account.UserName) || account.Id == QuickActionPlan.PrimaryId)
            throw new ArgumentException("请选择一个已配置的 Windows 后台账号。");
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        lock (ListenerLock)
        {
            var server = EnsureListener(address, port);
            var oldBinding = account.LanAgentBinding;
            string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var profile = new { serverUrl = "https://" + server.Endpoint, certificateSha256 = server.Pin,
                    token, accountId = account.Id, windowsUser = account.EffectiveRdpUserName,
                    rdpHost = RdpSessionOperation.NormalizeHost(account.RdpHost), bgiLogDirectory = logDirectory.Trim(), allowedPrograms };
                File.WriteAllText(temp, JsonSerializer.Serialize(profile, Json), new UTF8Encoding(false));
                var settings = App.Config.Settings;
                settings.LanAgentListenAddress = address;
                settings.LanAgentPort = port;
                account.LanAgentBinding = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
                try
                {
                    ConfigStore.SaveConfirmed(App.Config);
                    File.Move(temp, destination, true);
                }
                catch
                {
                    account.LanAgentBinding = oldBinding;
                    ConfigStore.SaveConfirmed(App.Config);
                    throw;
                }
                Disconnect(account.Id);
                AgentSync.RequestRecheck("局域网代理配对已更新");
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
                if (!App.Config.Accounts.Any(a => a?.LanAgentBinding?.Length == 64)) Stop();
            }
        }
    }

    internal static void Unpair(Account account)
    {
        lock (ListenerLock)
        {
            if (!ReferenceEquals(FindAccount(account.Id), account) || account.LanAgentBinding is not { Length: 64 })
                throw new ArgumentException("该账号的配对已变更，请重新打开设置。");
            string? previous = account.LanAgentBinding;
            account.LanAgentBinding = "revoked";
            try { ConfigStore.SaveConfirmed(App.Config); }
            catch { account.LanAgentBinding = previous; throw; }
            Disconnect(account.Id);
            if (!App.Config.Accounts.Any(a => a?.LanAgentBinding?.Length == 64)) Stop();
            AgentSync.RequestRecheck("局域网代理配对已解除");
        }
    }

    internal static void Stop()
    {
        lock (ListenerLock)
        {
            listener?.Dispose();
            listener = null;
            ListenFailure = "";
            foreach (var id in Channels.Keys) Disconnect(id);
        }
    }

    private static void Disconnect(string id)
    {
        if (!Channels.TryRemove(id, out var channel)) return;
        lock (channel)
        {
            channel.Wake.TrySetResult();
            channel.Pending?.Result.TrySetResult(ExecResult.Fail("配对连接已关闭，请核对被控端的执行状态。"));
        }
    }

    internal static Account? Authenticate(string accountId, string token)
    {
        if (token.Length != 64 || accountId.Length is 0 or > 128) return null;
        var account = FindAccount(accountId);
        if (account?.LanAgentBinding is not { Length: 64 } binding || !AccountScope.IsAllowed(account)) return null;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(binding), Encoding.ASCII.GetBytes(hash)) ? account : null;
    }

    private static Channel? AuthenticatedChannel(Account account, string token, bool create)
    {
        lock (ListenerLock)
        {
            var binding = account.LanAgentBinding;
            if (binding is not { Length: 64 } || !ReferenceEquals(Authenticate(account.Id, token), account) ||
                account.LanAgentBinding != binding) return null;
            if (Channels.TryGetValue(account.Id, out var existing))
            {
                if (IsCurrent(existing)) return existing;
                Disconnect(account.Id);
            }
            if (!create) return null;
            var channel = new Channel(account, binding);
            Channels[account.Id] = channel;
            return IsCurrent(channel) ? channel : null;
        }
    }

    internal static async Task<ExecResult> RunAsync(Account account, ActionItem action, Func<bool>? authorize, CancellationToken ct)
    {
        if (account.LanAgentBinding is not { Length: 64 })
            return ExecResult.Fail("此远端账号需要配对。请从中控台账号配置打开「配对局域网代理」。");
        if (!Channels.TryGetValue(account.Id, out var c) || !ReferenceEquals(c.Account, account) || !IsCurrent(c) || !IsOnline(c))
            return ExecResult.Fail("被控端的手动代理离线，请在目标 Windows 账号中启动代理。");
        var target = ModuleMessaging.RdpTarget.From(account);
        bool Authorized() => IsCurrent(c) && ModuleMessaging.RdpTarget.From(account) == target && QuickActionPlan.IsAuthorized(authorize);
        string kind = action.Kind switch { ActionKind.Launch => "open", ActionKind.Close => "close", ActionKind.Restart => "restart", _ => "" };
        if (kind.Length == 0) return ExecResult.Fail("该局域网快捷动作类型无效。");
        bool launches = action.Kind is ActionKind.Launch or ActionKind.Restart;
        if (launches && action.LaunchMode != ProgramLaunchMode.Explorer)
            return ExecResult.Fail("配对设备目前只支持原有的 EXE 启动方式，隐藏 BAT 仅适用于本机。");
        string executable = (action.ExePath ?? "").Trim().Trim('"');
        bool foreground = launches && string.Equals(Path.GetFileName(executable), "BetterGI.exe", StringComparison.OrdinalIgnoreCase);
        if (launches && BgiTaskArguments.HasTaskSwitch(action.Arguments) && (!foreground || !BgiTaskArguments.StartsTask(action.Arguments)))
            return ExecResult.Fail("BetterGI 任务需要配对设备中的实际 BetterGI.exe 及已授权的一条龙或配置组参数。");
        long lastBgiPoll = Volatile.Read(ref c.LastBgiForegroundPoll);
        if (foreground && (lastBgiPoll == 0 || Environment.TickCount64 - lastBgiPoll >= 45_000))
            return ExecResult.Fail("被控端代理需要更新后才能启动并确认 BetterGI 前台窗口。");
        var pending = new Pending(new(Guid.NewGuid().ToString("N"), kind, executable, action.Arguments ?? "",
            LaunchMode: launches ? nameof(ProgramLaunchMode.Explorer) : null, RequireBgiForeground: foreground), Authorized);
        var result = await DispatchAsync(c, pending, ct).ConfigureAwait(false);
        if (launches && result.Ok) result.Message += " 配对设备使用原有的 EXE 启动方式。";
        return result;
    }

    internal static Task<ExecResult> LogoffRdpAsync(Account account, ModuleMessaging.RdpTarget target, Func<bool> authorize)
    {
        if (target.Binding is not { Length: 64 } || RdpSessionOperation.IsLocalHost(target.Host))
            return Task.FromResult(ExecResult.Fail("无法核实目标电脑和配对状态，请先重新配对。"));
        if (!Channels.TryGetValue(account.Id, out var channel) || !ReferenceEquals(channel.Account, account) || !IsCurrent(channel) || !IsOnline(channel))
            return Task.FromResult(ExecResult.Fail("被控端的手动代理离线，请在目标 RDP 会话内启动代理。"));
        long last = Volatile.Read(ref channel.LastSelfLogoffPoll);
        if (last == 0 || Environment.TickCount64 - last >= 45_000)
            return Task.FromResult(ExecResult.Fail("被控端的手动代理尚未确认支持注销。请更新代理、重新导出配对文件，并在目标 RDP 会话中运行代理。"));

        bool Authorized() => IsCurrent(channel) && ModuleMessaging.RdpTarget.From(account) == target &&
            QuickActionPlan.IsAuthorized(authorize);
        var pending = new Pending(new(Guid.NewGuid().ToString("N"), RdpSessionOperation.SelfLogoffCapability, "", "", target.Host, target.Login), Authorized);
        return DispatchAsync(channel, pending, CancellationToken.None);
    }

    private static async Task<ExecResult> DispatchAsync(Channel c, Pending pending, CancellationToken ct)
    {
        if (!pending.Authorized() || ct.IsCancellationRequested) return ExecResult.Fail("操作已取消或授权已变更。");
        lock (c)
        {
            if (!IsCurrent(c)) return ExecResult.Fail("局域网配对已变更，请重新连接。");
            if (c.Pending != null) return ExecResult.Fail("该账号已有快捷动作正在执行。");
            c.Pending = pending;
            c.Wake.TrySetResult();
        }
        try { return await pending.Result.Task.WaitAsync(TimeSpan.FromSeconds(45), ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            lock (c)
            {
                if (ReferenceEquals(c.Pending, pending)) c.Pending = null;
                return ExecResult.Fail(pending.Claimed ? "被控端已领取指令，执行结果未确认。" : "被控端未领取指令，操作已取消。");
            }
        }
        finally { lock (c) { if (ReferenceEquals(c.Pending, pending)) c.Pending = null; } }
    }

    internal static async Task<object> PollAsync(Account account, string token, CancellationToken ct,
        bool supportsSelfLogoff = false, bool supportsBgiForeground = false)
    {
        ct.ThrowIfCancellationRequested();
        if (AuthenticatedChannel(account, token, create: true) is not { } c) return new { command = (Command?)null };
        long now = Environment.TickCount64;
        bool connected;
        Task wake;
        lock (c)
        {
            if (!IsCurrent(c) || ct.IsCancellationRequested) return new { command = (Command?)null };
            connected = !IsOnline(c);
            Volatile.Write(ref c.LastPoll, now);
            Volatile.Write(ref c.LastSelfLogoffPoll, supportsSelfLogoff ? now : 0);
            Volatile.Write(ref c.LastBgiForegroundPoll, supportsBgiForeground ? now : 0);
            if (c.Wake.Task.IsCompleted) c.Wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wake = c.Pending is { Claimed: false } queued && Supports(queued) ? Task.CompletedTask : c.Wake.Task;
        }
        if (connected) AgentSync.RequestRecheck("局域网代理命令通道已连接");
        try { await wake.WaitAsync(TimeSpan.FromSeconds(12), ct).ConfigureAwait(false); }
        catch (TimeoutException) { }
        Pending? job;
        lock (c) job = c.Pending is { Claimed: false } candidate && Supports(candidate) ? candidate : null;
        bool accepted = job != null && job.Authorized();
        lock (c)
        {
            Command? command = null;
            if (!ct.IsCancellationRequested && IsCurrent(c) && job is { Claimed: false } && ReferenceEquals(c.Pending, job))
            {
                if (accepted) { job.Claimed = true; command = job.Command; }
                else job.Result.TrySetResult(ExecResult.Fail(QuickActionPlan.AuthorizationChangedMessage));
            }
            return new { command };
        }
        bool Supports(Pending pending) => (!pending.Command.RequireBgiForeground || supportsBgiForeground) &&
            (pending.Command.Action != RdpSessionOperation.SelfLogoffCapability || supportsSelfLogoff);
    }

    internal static bool AuthorizeSelfLogoff(Account account, string token, string id)
    {
        if (AuthenticatedChannel(account, token, create: false) is not { } c) return false;
        Pending? job;
        lock (c) job = c.Pending;
        if (job == null || job.Command.Id != id || job.Command.Action != RdpSessionOperation.SelfLogoffCapability || !job.Authorized()) return false;
        lock (c)
        {
            if (!IsCurrent(c) || !ReferenceEquals(c.Pending, job) || !job.Claimed || job.Confirmed) return false;
            job.Confirmed = true;
            return true;
        }
    }

    internal static bool ReceiveResult(Account account, string token, string id, bool ok, string message)
    {
        if (AuthenticatedChannel(account, token, create: false) is not { } c) return false;
        lock (c)
            if (IsCurrent(c) && c.Pending is { Claimed: true } p && p.Command.Id == id &&
                (!ok || p.Command.Action != RdpSessionOperation.SelfLogoffCapability || p.Confirmed))
                return p.Result.TrySetResult(ok ? ExecResult.Success(message) : ExecResult.Fail(message));
        return false;
    }
}
