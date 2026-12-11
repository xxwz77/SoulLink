using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.CoopDogfood.Native;

namespace SoulLink.Services;

internal sealed record CoopRideMember(Guid Seat, string Uid, string Name, int Position, byte[]? NameImageBase64 = null);

internal static class CoopRideLaunch
{
    private static readonly ConcurrentDictionary<string,SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private const string Script = "ArtifactsGroupPurchasing";
    private const string LegacyRideScript = "SoulLinkCoop_ArtifactsGroupPurchasing_283";
    private const string PriorRideScript = "SoulLinkCoop_ArtifactsGroupPurchasing_283_RosterPng";
    private const string GuestReadyRideScript = "SoulLinkCoop_ArtifactsGroupPurchasing_283_GuestReady";
    private const string RideScript = "SoulLinkCoop_ArtifactsGroupPurchasing_283_Outcomes";
    private const string RideScriptPrefix = "SoulLinkCoop_ArtifactsGroupPurchasing_";

    internal static SemaphoreSlim InstallationGate(string exe) => Gates.GetOrAdd(exe, _ => new(1, 1));

    internal static Account[] LocalAccounts() => AccountScope.Accounts().Where(AccountScope.UsesLocalDelivery).ToArray();

    internal static string[] ConfigGroups(Account account) => BgiDataCenter.ListConfigs(account.UserName, "ScriptGroup")
        .Where(ValidGroupName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal static async Task<bool> RunAsync(string accountId, string groupName, Guid rideId, Guid executionId, Guid ownSeat,
        IReadOnlyList<CoopRideMember> members, Func<bool> authorized, CancellationToken ct)
    {
        int? sessionId = null;
        string phase = "binding";

        bool Fail(string reason, Exception? error = null)
        {
            string session = sessionId?.ToString(CultureInfo.InvariantCulture) ?? "unresolved";
            string exception = error == null ? "" : $" error={error.GetType().Name} hresult=0x{error.HResult:X8}";
            ApplicationLog.Write("app", $"feature=coop_depart session={session} ride={rideId:N} result=unconfirmed phase={phase}{exception}");
            CoopModuleActivity.Write(accountId, ownSeat, "发车准备", "失败", $"{reason}（车次标识 {rideId:N}）", sessionId);
            return false;
        }

        try
        {
            var cfg = App.Config;
            var account = cfg.Accounts.SingleOrDefault(a => a.Id == accountId);
            if (rideId == Guid.Empty || executionId == Guid.Empty || account == null || !authorized())
                return Fail("会话绑定或发车授权已失效。");
            if (!ValidGroupName(groupName)) return Fail("联机配置组名称无效。");

            phase = "bgi_path";
            string exe = BgiPathResolver.GetPath(account.UserName);
            if (!SoulLink.Relay.BgiSessionLaunch.TryExecutable(exe, out var fullExe) || !File.Exists(fullExe))
                return Fail("未找到该会话配置的 BetterGI.exe。");

            phase = "session";
            var session = SessionService.Find(await SessionService.QueryAsync(), account.UserName);
            if (session == null) return Fail("未找到目标 Windows 登录会话。");
            sessionId = session.Id;

            var gate = InstallationGate(fullExe);
            await gate.WaitAsync(ct);
            try
            {
                bool Current() => !ct.IsCancellationRequested && authorized() && cfg == App.Config &&
                    string.Equals(exe, BgiPathResolver.GetPath(account.UserName), StringComparison.OrdinalIgnoreCase);
                var owns = FlowRunner.BindLocalSession(accountId, session.Id, cfg, Current, out string sid);
                if (owns == null || !owns()) return Fail("无法核实目标会话的 Windows 用户或当前控制权。");

                phase = "configuration_group";
                string root = Path.GetDirectoryName(fullExe)!;
                string file = Path.Combine(root, "User", "ScriptGroup", groupName + ".json");
                if (!File.Exists(file)) return Fail("BetterGI 中找不到绑定的联机配置组。");
                if (!ValidPath(root, file)) return Fail("配置组路径无法安全核验。");

                phase = "shared_installation";
                if (cfg.Accounts.Any(other => other.Id != accountId &&
                    string.Equals(BgiPathResolver.GetPath(other.UserName), exe, StringComparison.OrdinalIgnoreCase)))
                    return Fail("多个账号绑定了同一套 BetterGI，无法安全修改联机配置组。");

                // Validate the group and the four members before interrupting the current task.
                phase = "configuration_content";
                if (!TryPrepare(File.ReadAllBytes(file), ownSeat, members, out _))
                    return Fail("配置组内容或本车名单校验未通过。");

                phase = "script_path";
                string scriptPath = Path.Combine(root, "User", "JsScript", Script, "main.js");
                if (!File.Exists(scriptPath) || !ValidPath(root, scriptPath))
                    return Fail("BetterGI 未找到现有的联机狗粮脚本 main.js。");

                phase = "stop_previous";
                var stopped = await BgiStartGuard.BeforeStartAsync(session.Id, fullExe, ct, authorize: owns);
                bool CanWrite() => owns() && ValidPath(root, file) && !BgiTaskPreparer.HasRunningProcess(session.Id, fullExe);
                if (!stopped.Ok || !CanWrite()) return Fail("未确认原 BetterGI 退出，或准备期间的会话授权已变化。");

                // BGI can save its settings while exiting. Apply the patch to that final version.
                phase = "configuration_recheck";
                byte[] before = File.ReadAllBytes(file);
                if (!TryPrepare(before, ownSeat, members, out var updated))
                    return Fail("原 BetterGI 退出后，配置组复查未通过。");

                phase = "configuration_write";
                if (!TryReplaceGroup(file, before, updated, CanWrite))
                    return Fail("配置组已变化，或写入后无法核验。");

                phase = "launch_receipt";
                var launched = await ActionService.LaunchFlowProgramAsync(accountId, session.Id, sid, fullExe,
                    "--startGroups \"" + groupName + "\"", root, ct, owns, false, ProgramLaunchMode.ChildProcess);
                if (!launched.Ok)
                    return Fail(launched.Message switch
                    {
                        "BetterGI 可能已启动，但未确认窗口取得前台。请查看目标会话。" => "BetterGI 可能已启动，但未确认窗口取得前台。",
                        "角色代理无法准备 BetterGI，请检查代理版本和投送状态。" => "角色代理无法准备 BetterGI，请检查代理版本和投送状态。",
                        "角色会话代理未在线。" => "角色会话代理未在线。",
                        "角色账号或登录会话已变化。" => "角色账号或登录会话已变化。",
                        "未收到角色代理的 BetterGI 前台确认，请查看目标会话。" => "未收到角色代理的 BetterGI 前台确认。",
                        _ => "启动请求未收到成功回执，请核对该会话同时间段的代理日志。"
                    });
                ApplicationLog.Write("app", $"feature=coop_depart session={session.Id} ride={rideId:N} result=started");
                return true;
            }
            finally { gate.Release(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
            or System.ComponentModel.Win32Exception or HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return Fail($"发车在 {phase} 阶段出现 {ex.GetType().Name}（0x{ex.HResult:X8}）。", ex);
        }
    }

    internal static bool TryReadSoloGroup(string exe, string name, out string file, out byte[] before, out byte[] updated)
    {
        file = "";
        before = updated = [];
        if (!ValidGroupName(name) || Path.GetDirectoryName(exe) is not { } root) return false;
        file = Path.Combine(root, "User", "ScriptGroup", name + ".json");
        if (!File.Exists(file) || !ValidPath(root, file)) return false;
        before = File.ReadAllBytes(file);
        return TryPrepareSolo(before, out updated);
    }

    internal static bool TryApplySoloGroup(string exe, string name, int sessionId, Func<bool> current)
    {
        if (!current() || !TryReadSoloGroup(exe, name, out var file, out var before, out var updated)) return false;
        return TryReplaceGroup(file, before, updated, () => current() && ValidPath(Path.GetDirectoryName(exe)!, file) &&
            !BgiTaskPreparer.HasRunningProcess(sessionId, exe));
    }

    private static bool TryReplaceGroup(string file, byte[] before, byte[] updated, Func<bool> canWrite)
    {
        if (!canWrite()) return false;
        if (ReferenceEquals(before, updated)) return before.AsSpan().SequenceEqual(File.ReadAllBytes(file));
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(updated);
                stream.Flush(flushToDisk: true);
            }
            if (!canWrite() || !before.AsSpan().SequenceEqual(File.ReadAllBytes(file))) return false;
            File.Replace(temp, file, null);
            return canWrite() && updated.AsSpan().SequenceEqual(File.ReadAllBytes(file));
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal static bool TryPrepareSolo(byte[] bytes, out byte[] updated)
    {
        updated = bytes;
        try
        {
            var document = ReadGroup(bytes);
            if (document?["projects"] is not JsonArray projects) return false;
            var bulk = projects.OfType<JsonObject>().Where(project =>
                string.Equals((project["folderName"] as JsonValue)?.GetValue<string>(),
                    DogfoodRecordReader.ScriptFolder, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (bulk.Length == 0) return true; // Existing custom solo groups can use a different script.
            if (bulk.Length != 1) return false;
            var settings = bulk[0]["jsScriptSettingsObject"];
            if (settings is not null and not JsonObject) return false;
            var fields = settings as JsonObject ?? new JsonObject();
            if (fields["onlyActivate"] is JsonValue current && current.TryGetValue<bool>(out var enabled) && enabled)
                return true;
            fields["onlyActivate"] = true;
            if (settings == null) bulk[0]["jsScriptSettingsObject"] = fields;
            updated = SerializeGroup(document);
            return true;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or ArgumentException)
        { return false; }
    }

    private static JsonNode? ReadGroup(byte[] bytes)
    {
        var utf8 = bytes.AsSpan();
        if (utf8.StartsWith(System.Text.Encoding.UTF8.Preamble)) utf8 = utf8[3..];
        return JsonNode.Parse(utf8, new JsonNodeOptions { PropertyNameCaseInsensitive = true });
    }

    private static byte[] SerializeGroup(JsonNode group) =>
        JsonSerializer.SerializeToUtf8Bytes(group, new JsonSerializerOptions { WriteIndented = true });

    internal static bool ValidGroupName(string value)=> !string.IsNullOrWhiteSpace(value) && value.Length<=100 &&
        value==value.Trim() && value.IndexOfAny(Path.GetInvalidFileNameChars())<0 && !value.Any(char.IsControl) &&
        value is not ("." or "..") && !value.EndsWith('.');
    private static bool ValidPath(string root,string path)
    {
        for(string? entry=path; entry!=null; entry=Path.GetDirectoryName(entry))
        {
            if ((File.GetAttributes(entry)&FileAttributes.ReparsePoint)!=0) return false;
            if(string.Equals(entry,root,StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
    private static bool Set(JsonObject node, string key, string value)
    {
        if (node[key] is JsonValue current && current.TryGetValue<string>(out var saved) && saved == value) return false;
        node[key] = value;
        return true;
    }

    private static bool IsRideScript(string? folder) => folder is
        Script or LegacyRideScript or PriorRideScript or GuestReadyRideScript or RideScript ||
        folder is not null && folder.Length == RideScriptPrefix.Length + 24 &&
        folder.StartsWith(RideScriptPrefix, StringComparison.Ordinal) &&
        folder.AsSpan(RideScriptPrefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0;

    internal static bool TryPrepare(byte[] bytes, Guid ownSeat, IReadOnlyList<CoopRideMember> members, out byte[] updated)
    {
        updated=[];
        if (members.Count!=4 || members.Any(m=>m==null || m.Seat==Guid.Empty || m.Uid.Length is <9 or >10 ||
            !m.Uid.All(char.IsAsciiDigit) || string.IsNullOrWhiteSpace(m.Name) || m.Name.Length>40 || m.Name.Any(char.IsControl)) ||
            members.DistinctBy(m=>m.Seat).Count()!=4 || members.DistinctBy(m=>m.Uid).Count()!=4 ||
            !members.Select(m=>m.Position).Order().SequenceEqual(new[]{1,2,3,4}) ||
            members.SingleOrDefault(m=>m.Seat==ownSeat) is not {} mine) return false;
        try
        {
            var group=ReadGroup(bytes);
            if (group?["projects"] is not JsonArray projects) return false;
            var scripts=projects.OfType<JsonObject>().Where(p=>IsRideScript(p["folderName"]?.GetValue<string>())).ToArray();
            if (scripts.Length!=1 || scripts[0]["jsScriptSettingsObject"] is not JsonObject settings) return false;
            bool changed = Set(scripts[0], "folderName", Script);
            changed |= Set(settings, "groupMode", "按照下列配置自动进入并运行");
            changed |= Set(settings, "runningOrder", "1");
            changed |= Set(settings, "yourIndex", mine.Position.ToString(CultureInfo.InvariantCulture));
            foreach (var member in members)
            {
                changed |= Set(settings, $"p{member.Position}UID", member.Uid);
                changed |= Set(settings, $"p{member.Position}Name", member.Name);
            }
            updated = changed ? SerializeGroup(group) : bytes;
            return true;
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or FormatException or ArgumentException) {return false;}
    }
}
