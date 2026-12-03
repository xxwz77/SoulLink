using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Agent;

internal static class LanAgent
{
    private static string PairingPath => Path.Combine(AppContext.BaseDirectory, LanAgentConfiguration.FileName);

    internal static int? RunIfConfigured()
    {
        string path = PairingPath;
        try
        {
            _ = File.GetAttributes(path);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ShowError(ex.Message);
        }

        try
        {
            var config = LanAgentConfiguration.Load(path);
            Directory.CreateDirectory(config.StateDirectory);
            using var lease = new FileStream(Path.Combine(config.StateDirectory, "运行锁"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            using var stop = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, args) => { args.Cancel = true; stop.Cancel(); };
            Console.CancelKeyPress += cancel;
            try { RunAsync(config, path, stop).GetAwaiter().GetResult(); }
            finally { Console.CancelKeyPress -= cancel; }
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            return ShowError(ex is IOException && (ex.HResult & 0xffff) == 32
                ? "该 Windows 用户已有此账号的局域网手动代理在运行。" : ex.Message);
        }
    }

    internal static int Check(bool quiet)
    {
        if (!quiet) return LanDiagnosticsWindow.Show(PairingPath);
        var result = LanDiagnostics.RunAsync(PairingPath, CancellationToken.None).GetAwaiter().GetResult();
        using var output = Console.OpenStandardOutput();
        output.Write(Encoding.UTF8.GetBytes(result.Report + Environment.NewLine));
        return result.Paired ? 0 : 4;
    }

    private static async Task RunAsync(LanAgentConfiguration config, string pairingPath, CancellationTokenSource stop)
    {
        using var connection = new LanAgentConnection(config);
        var commands = new LanAgentCommands(config, connection);
        var logs = new LanAgentLogFeed(config, connection);
        var commandLoop = commands.RunAsync(pairingPath, stop.Token);
        var logLoop = logs.RunAsync(stop.Token);
        try
        {
            if (config.LogDirectory.Length == 0) await commandLoop.ConfigureAwait(false);
            else await await Task.WhenAny(commandLoop, logLoop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (HttpRequestException ex) when (LanAgentStatus.IsAuthenticationFailure(ex))
        {
            new LanAgentStatus(config.StateDirectory, "连接状态.txt").Set("A 端未接受本配对，手动代理已退出。请在 A 端核对或重新导出配对文件。");
        }
        finally
        {
            stop.Cancel();
            try { await Task.WhenAll(commandLoop, logLoop).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (HttpRequestException ex) when (LanAgentStatus.IsAuthenticationFailure(ex)) { }
        }
    }

    private static int ShowError(string message)
    {
        MessageBox(IntPtr.Zero, message, "SoulLink 局域网手动代理", 0x00000030);
        return 4;
    }

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBox(IntPtr window, string text, string caption, uint type);
}

internal sealed class LanAgentCommands(LanAgentConfiguration config, LanAgentConnection connection)
{
    private sealed record Receipt(string Id, bool? Ok, string Message)
    {
        internal LanAgentResult ToResult() => new(Id, Ok ?? false, Ok == null
            ? "B 端上次执行时中断，结果未知，代理未重复执行该指令。" : Message);
    }

    private readonly LanAgentPrograms _programs = new(config);
    private readonly LanAgentStatus _status = new(config.StateDirectory, "连接状态.txt");

    internal async Task RunAsync(string pairingPath, CancellationToken ct)
    {
        string receipts = Path.Combine(config.StateDirectory, "commands");
        Directory.CreateDirectory(receipts);
        string pending = Path.Combine(config.StateDirectory, "pending.json");
        int delay = 1;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!HasPairing()) return;
            try
            {
                string pendingReceipt = LanAgentState.Read<string>(pending);
                if (Guid.TryParseExact(pendingReceipt, "N", out Guid pendingId))
                {
                    var previous = LanAgentState.Read<Receipt>(ReceiptPath(pendingId));
                    if (previous != null) await ReportAsync(previous, ct).ConfigureAwait(false);
                    File.Delete(pending);
                }

                var command = await connection.PollAsync(ct, supportsSelfLogoff: LanAgentRdpLogoff.CanAdvertise(config)).ConfigureAwait(false);
                if (!HasPairing()) return;
                _status.Set("已连接 A 端，正在等待快捷动作。");
                delay = 1;
                if (command != null)
                {
                    if (!Guid.TryParse(command.Id, out Guid id) || id == Guid.Empty)
                        throw new InvalidDataException("A 端返回了无效的快捷动作编号。");

                    string path = ReceiptPath(id);
                    var receipt = LanAgentState.Read<Receipt>(path);
                    if (receipt == null)
                    {
                        // Claim and persist the ID before performing any side effect.
                        LanAgentState.Write(path, new Receipt(command.Id, null, ""));
                        LanAgentState.Write(pending, id.ToString("N"));
                        var result = command.Action == Services.RdpSessionOperation.SelfLogoffCapability
                            ? await LanAgentRdpLogoff.ExecuteAsync(config, command, id, connection, HasPairing, ct).ConfigureAwait(false)
                            : await _programs.ExecuteAsync(command, ct).ConfigureAwait(false);
                        LanAgentState.Write(path, new Receipt(result.Id, result.Ok, result.Message));
                    }
                    else
                    {
                        LanAgentState.Write(pending, id.ToString("N"));
                    }
                    continue;
                }
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && LanAgentStatus.IsRecoverable(ex)
                && !LanAgentStatus.IsAuthenticationFailure(ex))
            {
                _status.Set("连接或执行暂时失败，正在重试。" + LanAgentStatus.Detail(ex));
                await Task.Delay(TimeSpan.FromSeconds(delay), ct).ConfigureAwait(false);
                delay = Math.Min(delay * 2, 30);
            }
        }

        bool HasPairing()
        {
            if (File.Exists(pairingPath)) return true;
            _status.Set("局域网配对文件已移除，手动代理已退出。");
            return false;
        }

        string ReceiptPath(Guid id) => Path.Combine(receipts, id.ToString("N") + ".json");
    }

    private async Task ReportAsync(Receipt receipt, CancellationToken ct)
    {
        try { await connection.ReportAsync(receipt.ToResult(), ct).ConfigureAwait(false); }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.Gone)
        {
            // A already finalized the claimed command. Keep the local receipt to deduplicate its ID.
        }
    }
}

internal static class LanAgentState
{
    internal static T Read<T>(string path) where T : class
    {
        try
        {
            using var file = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(file, LanAgentConfiguration.Json);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static void Write<T>(string path, T value)
    {
        string temporary = path + ".tmp";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, value, LanAgentConfiguration.Json);
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }
}

internal sealed class LanAgentStatus(string directory, string filename)
{
    private string _lastMessage;

    internal void Set(string message)
    {
        if (_lastMessage == message) return;
        Services.ApplicationLog.Write("lan", message);
        _lastMessage = message;
        try
        {
            File.WriteAllText(Path.Combine(directory, filename), $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}\r\n{message}\r\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static bool IsRecoverable(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException
        or HttpRequestException or JsonException or OperationCanceledException;

    internal static bool IsAuthenticationFailure(Exception ex) =>
        ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden };

    internal static string Detail(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => "A 端未接受本配对，请核对账号和配对文件。",
        HttpRequestException { StatusCode: HttpStatusCode status } => $"A 端返回 HTTP {(int)status}。",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "TLS 校验失败，请核对 A 端证书指纹、地址和系统时间。",
        HttpRequestException => "无法连接 A 端，请核对网络、地址和端口。",
        OperationCanceledException => "A 端未在限时内响应。",
        JsonException => "A 端响应或本地状态文件的格式无效。",
        _ => ex.Message
    };
}
