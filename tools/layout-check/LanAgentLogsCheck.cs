using System.Diagnostics;
using System.Globalization;
using System.Text;
using SoulLink.Services;

internal static class LanAgentLogsCheck
{
    private const string Generation1 = "0123456789ABCDEF0123456789ABCDEF";
    private const string Generation2 = "1123456789ABCDEF0123456789ABCDEF";
    private const string Account = "lan-account-1";
    private const int SourceOffset = 810;

    private static async Task Main(string[] args)
    {
        string dayText = DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string file = "better-genshin-impact" + dayText + ".log";
        string rotated = "better-genshin-impact" + dayText + "_001.log";
        byte[] line = Encoding.UTF8.GetBytes("[02:00:00.001] [INF] 配置组 \"局域网\" 加载完成，共3个脚本，开始执行\r\n");
        if (args is ["restart"])
        {
            Assert(LanAgentLogs.ReadOffset(Account, file, Generation1) == line.Length, "durable original offset");
            Assert(LanAgentLogs.ReadOffset(Account, file, Generation2) == line.Length, "durable replaced offset");
            var snapshot = LanAgentLogs.Snapshot(Account);
            Assert(snapshot.Files.Count == 3 && snapshot.Files[^1].Sequence == 1, "persistent generation ordering");
            return;
        }

        string fixture = Path.Combine(Path.GetTempPath(), "soullink-lan-logs-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixture);
        Environment.SetEnvironmentVariable("SOULLINK_LAN_LOG_FIXTURE", fixture);
        try
        {
            Assert(LanAgentLogs.ReadOffset(Account, file, Generation1) == 0, "new file offset");
            Assert(await Append(Account, file, Generation1, 1, line) == 0, "initial gap rejected");
            int split = Array.FindIndex(line, b => b >= 128) + 1;
            Assert(await Append(Account, file, Generation1, 0, line.AsMemory(0, split)) == split, "initial chunk");
            var path = LanAgentLogs.Snapshot(Account).Files.Single().Path;
            Assert(await Append(Account, file, Generation1, split, line.AsMemory(split)) == line.Length, "remaining UTF-8 bytes");
            Assert(await Append(Account.ToUpperInvariant(), file.ToUpperInvariant(), Generation1.ToLowerInvariant(), 0, line)
                == line.Length, "identical retry");
            Assert(await Append(Account, file, Generation1, line.Length + 1, line) == line.Length, "gap rejected");
            await Reject(() => Append(Account, file, Generation1, 0, "different"u8.ToArray()), "conflicting replay");
            await Reject(() => Append(Account, "..\\" + file, Generation1, 0, line), "path traversal");
            await Reject(() => Append(Account, file, "invalid-source", 0, line), "invalid generation");
            await Reject(() => Append(Account, file, Generation1, line.Length, new byte[LanAgentLogs.MaxChunkBytes + 1]), "oversized chunk");
            await Reject(() => LanAgentLogs.AppendAsync(Account, file, Generation1, line.Length, 1000, line, default), "invalid offset minutes");
            await Reject(() => LanAgentLogs.AppendAsync(Account, file, Generation1, line.Length, 0, line, default), "changed offset minutes");
            Assert(await Append("lan-account-2", file, Generation1, 0, "remote 2"u8.ToArray()) == 8, "second account");
            Assert(!string.Equals(path, LanAgentLogs.Snapshot("lan-account-2").Files.Single().Path, StringComparison.OrdinalIgnoreCase),
                "isolated account paths");
            Assert(await Append(Account, file, Generation2, 0, line) == line.Length, "replacement starts from zero");
            Assert(await Append(Account, rotated, Generation2, 0, line) == line.Length, "numbered rollover");
            Assert(LanAgentLogs.Snapshot(Account).Files[^1].Sequence == 1, "rollover is newest");

            using (var stream = File.OpenRead(path))
            {
                var cursor = new BgiLogReadCursor();
                Assert(cursor.Read(stream, new byte[split], split).Length == 0, "withhold partial UTF-8 line");
                string text = cursor.Read(stream, new byte[line.Length], line.Length - split);
                var batch = new BgiLogBatch(text, path, sourceUtcOffset: TimeSpan.FromMinutes(SourceOffset));
                Assert(batch.GroupEvents.Single().Name == "局域网", "central parser recognized group");
                Assert(batch.TryWallTime(batch.Lines[0].Timestamp, out DateTime at), "central parser recognized source time");
                var day = DateTime.ParseExact(dayText, "yyyyMMdd", CultureInfo.InvariantCulture);
                var expected = new DateTimeOffset(day.AddHours(2).AddMilliseconds(1), TimeSpan.FromMinutes(SourceOffset));
                Assert(new DateTimeOffset(at).ToUnixTimeMilliseconds() == expected.ToUnixTimeMilliseconds(), "convert B time to true UTC");
            }

            var child = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(child.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                child.ArgumentList.Add(typeof(LanAgentLogsCheck).Assembly.Location);
            child.ArgumentList.Add("restart");
            using var process = Process.Start(child) ?? throw new InvalidOperationException("restart process unavailable");
            await process.WaitForExitAsync();
            Assert(process.ExitCode == 0, "restart validation");
            Console.WriteLine("LAN log storage, restart, replay, rotation, isolation and timezone checks passed.");
        }
        finally
        {
            foreach (var path in Directory.EnumerateFiles(fixture, "*", SearchOption.AllDirectories))
                File.Delete(path);
            foreach (var path in Directory.EnumerateDirectories(fixture, "*", SearchOption.AllDirectories).OrderByDescending(path => path.Length))
                Directory.Delete(path);
            Directory.Delete(fixture);
        }
    }

    private static Task<long> Append(string account, string file, string source, long offset, ReadOnlyMemory<byte> data)
        => LanAgentLogs.AppendAsync(account, file, source, offset, SourceOffset, data, default);

    private static async Task Reject(Func<Task<long>> action, string label)
    {
        try { await action(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException(label);
    }

    private static void Assert(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
    }
}

namespace SoulLink.Services
{
    internal static class AppIdentity
    {
        internal static string DataDir => Environment.GetEnvironmentVariable("SOULLINK_LAN_LOG_FIXTURE")
            ?? throw new InvalidOperationException("Fixture directory is missing");
    }

    internal static class AccountScope
    {
        internal static bool IsLanAgentPaired(SoulLink.Models.Account account) => false;
    }
}

namespace SoulLink.Models
{
    internal sealed record Account(string Id, string UserName);
}
