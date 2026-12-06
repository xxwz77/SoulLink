using System.Collections;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using SoulLink;
using SoulLink.Models;
using SoulLink.Services;

internal static class WorkbenchRelayCheck
{
    private const string Route = "/api/workbench/run";
    private const string FixtureReceipt = "fixture agent acknowledged";
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly Func<(bool CanLive, bool CanControl)> Allow = () => (true, true);
    private static readonly Type Tunnel = typeof(RemoteDeviceTunnel);
    private static readonly MethodInfo Reply = Tunnel.GetMethod("ReplyAsync", BindingFlags.NonPublic | BindingFlags.Static)!;

    internal static int Run()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new Thread(() =>
        {
            try
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var scenarios = app.Dispatcher.InvokeAsync(async () =>
                {
                    try { await RunScenariosAsync(); }
                    finally { app.Shutdown(); }
                }).Task.Unwrap();
                app.Run();
                scenarios.GetAwaiter().GetResult();
                completed.SetResult();
            }
            catch (Exception error) { completed.SetException(error); }
        })
        { IsBackground = true };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        completed.Task.WaitAsync(TimeSpan.FromSeconds(45)).GetAwaiter().GetResult();
        return 0;
    }

    private static async Task RunScenariosAsync()
    {
        string agentToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var account = new Account
        {
            Id = Guid.NewGuid().ToString("N"),
            UserName = "workbench-relay-fixture",
            LanAgentBinding = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(agentToken)))
        };
        var config = new AppConfig { Accounts = [account] };
        config.Settings.RemoteControlAccountIds = [account.Id];
        typeof(App).GetProperty(nameof(App.Config))!.SetValue(null, config);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var test = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        using var agentLifetime = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        using var healthyTunnel = new CancellationTokenSource();
        var seen = new ConcurrentQueue<string>();
        var agent = SimulateAgentAsync(account, agentToken, seen, agentLifetime.Token);
        try
        {
            ActionItem AddAction(string name, int delay)
            {
                var action = new ActionItem
                {
                    AccountId = account.Id, Name = name, Arguments = name, ExePath = "fixture.exe",
                    StopBgiFirst = false, DelaySeconds = delay
                };
                config.Actions.Add(action);
                return action;
            }

            async Task<string> StartAsync(ActionItem action, Func<(bool, bool)> permissions, CancellationToken tunnel)
            {
                var (status, body) = await ExchangeAsync(listener, "POST", "", action, permissions, tunnel, test.Token);
                Check(status == 200 && body.GetProperty("ok").GetBoolean(), "POST admitted " + action.Name + " " + body);
                return body.GetProperty("runId").GetString();
            }

            async Task<JsonElement> StatusAsync(string runId, Func<(bool, bool)> permissions, CancellationToken tunnel)
            {
                var (status, body) = await ExchangeAsync(listener, "GET", "?id=" + runId, null, permissions, tunnel, test.Token);
                Check(status == 200, "run status HTTP response");
                return body;
            }

            async Task<JsonElement> WaitForFinishAsync(string runId)
            {
                while (true)
                {
                    var body = await StatusAsync(runId, Allow, healthyTunnel.Token);
                    if (body.GetProperty("finished").GetBoolean()) return body;
                    await Task.Delay(100, test.Token);
                }
            }

            async Task ExpectDeniedAsync(string runId, string scenario)
            {
                var body = await WaitForFinishAsync(runId);
                Check(!body.GetProperty("ok").GetBoolean() &&
                    body.GetProperty("message").GetString() == QuickActionPlan.AuthorizationChangedMessage,
                    scenario + " must revoke this job " + body);
                Check(seen.SequenceEqual(["normal reply closure"]), scenario + " must leave the agent untouched");
                Console.WriteLine("PASS " + scenario);
            }

            var normal = AddAction("normal reply closure", 1);
            string normalRun = await StartAsync(normal, Allow, healthyTunnel.Token);
            var success = await WaitForFinishAsync(normalRun);
            Check(success.GetProperty("ok").GetBoolean() && success.GetProperty("message").GetString().StartsWith(
                FixtureReceipt, StringComparison.Ordinal), "a normally closed reply must let a delayed job finish " + success);
            Check(seen.SequenceEqual([normal.Name]), "the simulated agent receives the accepted job exactly once");
            Console.WriteLine("PASS normal reply closure, delayed dispatch and status");

            int hasControl = 1;
            (bool, bool) AccountGrant() => (true, Volatile.Read(ref hasControl) == 1);
            string revokedRun = await StartAsync(AddAction("control revoked", 2), AccountGrant, healthyTunnel.Token);
            Volatile.Write(ref hasControl, 0);
            var hidden = await StatusAsync(revokedRun, AccountGrant, healthyTunnel.Token);
            Check(!hidden.GetProperty("ok").GetBoolean() && hidden.GetProperty("finished").GetBoolean(),
                "the revoked connection cannot read job status");
            await ExpectDeniedAsync(revokedRun, "dynamic control revocation");

            using var disconnectedTunnel = new CancellationTokenSource();
            string disconnectedRun = await StartAsync(AddAction("control disconnected", 2), Allow, disconnectedTunnel.Token);
            disconnectedTunnel.Cancel();
            await ExpectDeniedAsync(disconnectedRun, "control tunnel disconnected after acknowledgement");

            var edited = AddAction("action edited", 2);
            string editedRun = await StartAsync(edited, Allow, healthyTunnel.Token);
            edited.Arguments = "replacement";
            await ExpectDeniedAsync(editedRun, "action definition changed after acknowledgement");

            var canceled = AddAction("reply closed before dispatch", 1);
            var jobs = (IDictionary)typeof(WebServer).GetField("WorkbenchJobs", BindingFlags.NonPublic | BindingFlags.Static)!
                .GetValue(null)!;
            int acceptedCount = jobs.Count;
            var checkedGrant = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int grantReads = 0;
            (bool, bool) GrantBeforeDispatch()
            {
                if (Interlocked.Increment(ref grantReads) == 2) checkedGrant.TrySetResult();
                return Allow();
            }

            // Keep the WPF dispatcher occupied until the peer has closed and ReplyAsync has seen the cancellation.
            Task.Run(async () =>
            {
                var reply = StartReply(listener, "POST", "", canceled, GrantBeforeDispatch, healthyTunnel.Token);
                using var client = await listener.AcceptTcpClientAsync(test.Token);
                using var socket = await AcceptWebSocketAsync(client, test.Token);
                await checkedGrant.Task.WaitAsync(Timeout, test.Token);
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", test.Token);
                await reply.WaitAsync(Timeout, test.Token);
            }, test.Token).WaitAsync(Timeout, test.Token).GetAwaiter().GetResult();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(jobs.Count == acceptedCount && seen.SequenceEqual([normal.Name]),
                "a reply closed before dispatcher acceptance must leave no job or agent command");
            Console.WriteLine("PASS pre-acceptance reply cancellation");
        }
        finally
        {
            agentLifetime.Cancel();
            await agent;
            LanAgentHost.Stop();
        }
    }

    private static async Task SimulateAgentAsync(Account account, string token, ConcurrentQueue<string> seen, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var poll = await LanAgentHost.PollAsync(account, token, ct);
                var command = JsonSerializer.SerializeToElement(poll, Wire).GetProperty("command");
                if (command.ValueKind == JsonValueKind.Object)
                {
                    seen.Enqueue(command.GetProperty("arguments").GetString());
                    LanAgentHost.ReceiveResult(account, token, command.GetProperty("id").GetString()!, true, FixtureReceipt);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static Task StartReply(TcpListener listener, string method, string query, ActionItem action,
        Func<(bool, bool)> permissions, CancellationToken tunnel)
    {
        var uri = new Uri($"ws://{listener.LocalEndpoint}/fixture");
        string data = action == null ? null : Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
            new { kind = "action", id = action.Id, accountId = action.AccountId }, Wire));
        object request = Activator.CreateInstance(Tunnel.GetNestedType("Request", BindingFlags.NonPublic)!,
            [Guid.NewGuid().ToString("N"), method, Route, query, data, null])!;
        // The workbench route does not use the video streams or the local features lease.
        return (Task)Reply.Invoke(null, [uri, "fixture", request, permissions, null, null, false, tunnel])!;
    }

    private static async Task<(int Status, JsonElement Body)> ExchangeAsync(TcpListener listener, string method, string query,
        ActionItem action, Func<(bool, bool)> permissions, CancellationToken tunnel, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Timeout);
        var reply = StartReply(listener, method, query, action, permissions, tunnel);
        using var client = await listener.AcceptTcpClientAsync(deadline.Token);
        using var socket = await AcceptWebSocketAsync(client, deadline.Token);
        byte[] buffer = new byte[4096];
        var header = await socket.ReceiveAsync(buffer.AsMemory(), deadline.Token);
        Check(header.MessageType == WebSocketMessageType.Text && header.EndOfMessage, "a complete reply header is required");
        using var metadata = JsonDocument.Parse(buffer.AsMemory(0, header.Count));
        int status = metadata.RootElement.GetProperty("status").GetInt32();
        using var body = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), deadline.Token);
            if (part.MessageType == WebSocketMessageType.Close) break;
            Check(part.MessageType == WebSocketMessageType.Binary, "a binary reply payload is required");
            body.Write(buffer, 0, part.Count);
        }
        Check(socket.CloseStatus == WebSocketCloseStatus.NormalClosure, "the desktop closed the reply normally");
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", deadline.Token);
        await reply.WaitAsync(deadline.Token);
        body.Position = 0;
        using var json = JsonDocument.Parse(body);
        return (status, json.RootElement.Clone());
    }

    private static async Task<WebSocket> AcceptWebSocketAsync(TcpClient client, CancellationToken ct)
    {
        var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        string line = await reader.ReadLineAsync(ct);
        Check(line == "GET /fixture HTTP/1.1", "unexpected loopback WebSocket handshake");
        const string header = "Sec-WebSocket-Key:";
        string key = null;
        while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(ct)))
            if (line.StartsWith(header, StringComparison.OrdinalIgnoreCase))
                key = line[header.Length..].Trim();
        Check(!string.IsNullOrEmpty(key), "the loopback WebSocket key is required");
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(
            key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\n" +
            "Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n"), ct);
        return WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.Zero);
    }

    private static void Check(bool value, string reason)
    {
        if (!value) throw new InvalidOperationException(reason);
    }
}
