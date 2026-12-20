using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;

namespace SoulLink.Agent;

internal sealed class LanDiagnostics
{
    private readonly List<string> lines = [];
    internal bool Paired { get; private set; }
    internal string Report => string.Join(Environment.NewLine, lines);

    private void Add(string state, string step, string message) => lines.Add($"[{state}] {step}　{message}");

    internal static async Task<LanDiagnostics> RunAsync(string pairingPath, CancellationToken token)
    {
        var report = new LanDiagnostics();
        report.lines.Add($"SoulLink 局域网连接诊断 · 代理 {typeof(LanDiagnostics).Assembly.GetName().Version?.ToString(3)} · {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        LanAgentConfiguration config;
        try
        {
            config = LanAgentConfiguration.Load(pairingPath);
            report.Add("通过", "配对文件与 Windows 用户", "被控端的当前 Windows 用户与配对文件一致。");
        }
        catch (Exception ex) when (LocalError(ex))
        {
            string detail = ex switch
            {
                FileNotFoundException or DirectoryNotFoundException => "请在控制端的「设置 → 局域网与网页 → 局域网手动代理」导出配对文件，放到被控端的手动代理旁。",
                InvalidDataException => ex.Message,
                _ => "请确认被控端当前用户有权读取配对文件，并检查其中的本地路径。"
            };
            report.Add("失败", "配对文件与 Windows 用户", detail);
            foreach (string step in new[] { "TCP 端口", "TLS 证书", "账号配对", "BGI 日志目录", "快捷动作程序" })
                report.Add("跳过", step, "请先完成配对文件与 Windows 用户检查。");
            return report;
        }
        await report.CheckNetworkAsync(config, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        report.CheckLogs(config);
        report.CheckPrograms(config);
        return report;
    }

    private async Task CheckNetworkAsync(LanAgentConfiguration config, CancellationToken token)
    {
        string host = config.Server.IdnHost, endpoint = config.Server.Authority;
        using var tcpDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        tcpDeadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var probe = new TcpClient();
            await probe.ConnectAsync(host, config.Server.Port, tcpDeadline.Token).ConfigureAwait(false);
            Add("通过", "TCP 端口", $"被控端可以连接控制端的 {endpoint}。");
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is SocketException or OperationCanceledException)
        {
            string hint = ex switch
            {
                SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }
                    => "被控端无法解析控制端的名称。请在控制端选择可达的局域网 IPv4 地址并重新导出。",
                SocketException { SocketErrorCode: SocketError.ConnectionRefused }
                    => "连接被拒绝。请在控制端打开 SoulLink，核对监听地址和端口。",
                _ => "请核对两台电脑的网络，在控制端检查代理监听及防火墙是否允许被控端访问此 TCP 端口。"
            };
            Add("失败", "TCP 端口", $"被控端无法连接 {endpoint}。{hint}");
            Add("跳过", "TLS 证书", "请先连通控制端的 TCP 端口。");
            Add("跳过", "账号配对", "尚未建立安全连接。");
            return;
        }

        bool certificateAccepted = false;
        using var connection = new LanAgentConnection(config, valid => certificateAccepted = valid);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        Exception failure = null;
        try
        {
            await connection.CheckAsync(config.AccountId, deadline.Token).ConfigureAwait(false);
            Paired = true;
        }
        catch (Exception ex) when (!token.IsCancellationRequested && LanAgentStatus.IsRecoverable(ex)) { failure = ex; }
        if (!certificateAccepted)
        {
            Add("失败", "TLS 证书", "请确认此端口由控制端的 SoulLink 监听、两台电脑时间正确，并核对配对文件是否来自这台控制端电脑。");
            Add("跳过", "账号配对", "证书未通过校验。");
            return;
        }
        Add("通过", "TLS 证书", "控制端的证书、有效期和配对指纹通过校验。");
        if (Paired) Add("通过", "账号配对", "控制端接受了此账号。可以在被控端启动手动代理。");
        else Add("失败", "账号配对", failure switch
        {
            HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } =>
                "控制端拒绝了配对。请在控制端核对账号，若已重新配对，请把最新的配对文件复制到被控端。",
            HttpRequestException { StatusCode: HttpStatusCode.NotFound } =>
                "请核对控制端的主程序版本和监听端口，该地址未提供配对检查。",
            _ => "控制端未返回有效的账号确认，请在控制端刷新配对状态后重试。"
        });
    }

    private void CheckLogs(LanAgentConfiguration config)
    {
        const string step = "BGI 日志目录";
        if (config.LogDirectory.Length == 0) { Add("提醒", step, "还未配置被控端的 BetterGI 日志目录。"); return; }
        try
        {
            LanAgentConfiguration.VerifyLocalPath(config.LogDirectory);
            var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
            string file = Directory.EnumerateFiles(config.LogDirectory, LanBgiLogName.SearchPattern, options)
                .FirstOrDefault(path => LanBgiLogName.TryParse(Path.GetFileName(path), out var day, out _) &&
                    LanBgiLogName.IsTransferDate(day, DateTime.UtcNow.Date));
            if (file == null) { Add("提醒", step, "目录可访问，目前没有可同步的近期 BGI 日志。"); return; }
            using var input = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Add("通过", step, "找到了可读取的近期 BGI 日志。");
        }
        catch (Exception ex) when (LocalError(ex)) { Add("提醒", step, "请核对被控端的日志目录是否存在，以及当前用户的读取权限。"); }
    }

    private void CheckPrograms(LanAgentConfiguration config)
    {
        const string step = "快捷动作程序";
        if (config.Programs.Count == 0) { Add("提醒", step, "尚未为此账号配置允许的程序。"); return; }
        int available = 0;
        foreach (string path in config.Programs)
        {
            try
            {
                LanAgentConfiguration.VerifyLocalPath(path);
                using var file = File.OpenRead(path);
                if (LanAgentPrograms.AllowsExecutable(path)) available++;
            }
            catch (Exception ex) when (LocalError(ex) || ex is System.ComponentModel.Win32Exception) { }
        }
        Add(available == config.Programs.Count ? "通过" : "提醒", step, $"允许列表中有 {available}/{config.Programs.Count} 个程序可读取且符合执行规则。");
    }

    private static bool LocalError(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException or System.Security.SecurityException;
}
