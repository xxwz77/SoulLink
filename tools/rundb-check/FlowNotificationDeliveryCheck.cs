using System.IO;
using System.Windows;
using SoulLink.Models;
using SoulLink.Plugins;
using SoulLink.Services;

internal static class FlowNotificationDeliveryCheck
{
    private sealed class Sink(string id, bool pictures) : IFlowNotificationChannel
    {
        public string Id => id;
        public bool SupportsFlowScreenshot => pictures;
        internal List<(string Account, string Body, byte[] Image)> Sent = [];
        public Task<DesktopPluginOperationResult> SendFlowNotificationAsync(string accountId, string title,
            string body, byte[] screenshot, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Sent.Add((accountId, body, screenshot));
            return Task.FromResult(new DesktopPluginOperationResult(true, "测试接收完成"));
        }
        public void Start() { }
        public Task StopAsync() => Task.CompletedTask;
        public FrameworkElement CreateLobbyView() => throw new NotSupportedException();
        public void SetLobbyViewActive(FrameworkElement view, bool active) { }
    }

    internal static async Task<int> RunAsync()
    {
        var first = new Sink("photos", true);
        var second = new Sink("mail", true);
        var textOnly = new Sink("text", false);
        var channels = new[] { first, second, textOnly }.ToDictionary(c => c.Id);
        string[] raw = ["[12:00:03.000]   装备已处置  ", "[12:00:03.431] 切换队伍"];
        byte[] jpeg = [0xff, 0xd8, 0xff, 0xd9];
        int captures = 0;
        bool failCapture = false;
        Task<byte[]> Capture(string account, Func<bool> allowed, CancellationToken ct)
        {
            Check(account == "case-one" && allowed(), "only the selected account may be captured");
            captures++;
            if (failCapture) throw new IOException("测试采集不可用");
            return Task.FromResult(jpeg);
        }
        var node = new FlowNode();
        Task<(bool ok, string msg)> Send(IReadOnlyList<string> lines, CancellationToken ct = default) =>
            FlowNotificationDispatcher.DeliverAsync("case-one", node, lines, id => channels.GetValueOrDefault(id), Capture, ct);

        node.Set("channels", "photos,mail,photos");
        node.Set("sendScreenshot", "true");
        var both = await Send(raw);
        Check(both.ok && captures == 1 && first.Sent.Count == 1 && second.Sent.Count == 1 && textOnly.Sent.Count == 0,
            "multiple selected channels receive one captured frame and no duplicate send");
        Check(first.Sent.Single() == ("case-one", string.Join('\n', raw), jpeg) && second.Sent.Single() == first.Sent.Single(),
            "original spaces, timestamps, line order, and image survive delivery");

        node.Set("channels", "text");
        Check(!(await Send(raw)).ok && textOnly.Sent.Single().Body == string.Join('\n', raw) &&
            textOnly.Sent.Single().Image == null && captures == 1, "text-only channel reports unsupported image without redundant capture");
        node.Set("channels", "photos");
        node.Set("sendScreenshot", "false");
        Check(!(await Send([])).ok && first.Sent.Count == 1 && captures == 1, "no matching log sends no substitute");
        node.Set("sendScreenshot", "true");
        Check(!(await Send([])).ok && first.Sent.Count == 2 && first.Sent.Last().Image == jpeg && first.Sent.Last().Body == "",
            "a requested screenshot can still be delivered when the snapshot has no matching log");
        failCapture = true;
        Check(!(await Send(raw)).ok && first.Sent.Last().Body == string.Join('\n', raw) && first.Sent.Last().Image == null,
            "a failed capture preserves requested log delivery");
        node.Set("sendRawLog", "false");
        node.Set("channels", "offline");
        Check(!(await Send(raw)).ok && captures == 3, "stopped modules cause no capture or fallback broadcast");
        node.Set("channels", "photos");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Check(!(await Send(raw, cancelled.Token)).ok && captures == 3, "cancelled operation sends nothing");
        Console.WriteLine("PASS 8 第三方通知派送检查；使用本地模拟渠道，无外发。");
        return 0;
    }

    private static void Check(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }
}
