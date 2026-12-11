using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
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
    private const int RideScriptKeyLength = 24;
    private sealed record ScriptCopy(string Folder, byte[] Main, byte[] Manifest, byte[] Settings);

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
                if (!TryPrepare(File.ReadAllBytes(file), ownSeat, members, RideScript, out _))
                    return Fail("配置组内容或本车名单校验未通过。");

                phase = "script_adapter";
                string scripts = Path.Combine(root, "User", "JsScript");
                string scriptPath = Path.Combine(scripts, Script, "main.js");
                if (!File.Exists(scriptPath) || !ValidPath(root, scriptPath))
                    return Fail("BetterGI 未找到可用的联机狗粮脚本 main.js。");
                var adapter = MojangRosterAdapter.Build(File.ReadAllBytes(scriptPath));
                if (adapter == null) return Fail("联机狗粮脚本中缺少发车所需的代码位置，或同一位置无法唯一确定。");
                var script = ReadScriptCopy(root, scripts, adapter);
                if (script == null) return Fail("联机狗粮脚本缺少可读取的 manifest.json 或 settings.json。");

                phase = "stop_previous";
                var stopped = await BgiStartGuard.BeforeStartAsync(session.Id, fullExe, ct, authorize: owns);
                bool CanWrite() => owns() && ValidPath(root, file) && !BgiTaskPreparer.HasRunningProcess(session.Id, fullExe);
                if (!stopped.Ok || !CanWrite()) return Fail("未确认原 BetterGI 退出，或准备期间的会话授权已变化。");

                // BGI can save its settings while exiting. Apply the patch to that final version.
                phase = "configuration_recheck";
                byte[] before = File.ReadAllBytes(file);
                if (!TryPrepare(before, ownSeat, members, script.Folder, out var updated))
                    return Fail("原 BetterGI 退出后，配置组复查未通过。");

                phase = "ride_script";
                if (!StageScript(scripts, script, ownSeat, rideId, executionId, members, CanWrite))
                    return Fail("未能准备发车脚本、昵称截图或本车匹配文件。");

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

    private static ScriptCopy? ReadScriptCopy(string root, string scripts, byte[] adapter)
    {
        string manifestPath = Path.Combine(scripts, Script, "manifest.json");
        string settingsPath = Path.Combine(scripts, Script, "settings.json");
        if (!File.Exists(manifestPath) || !File.Exists(settingsPath) ||
            !ValidPath(root, manifestPath) || !ValidPath(root, settingsPath)) return null;
        var manifest = File.ReadAllBytes(manifestPath);
        var settings = File.ReadAllBytes(settingsPath);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(SHA256.HashData(adapter));
        hash.AppendData(SHA256.HashData(manifest));
        hash.AppendData(SHA256.HashData(settings));
        string key = Convert.ToHexStringLower(hash.GetHashAndReset())[..RideScriptKeyLength];
        return new ScriptCopy(RideScriptPrefix + key, adapter, manifest, settings);
    }

    private static bool StageScript(string scripts,ScriptCopy script,Guid ownSeat,Guid rideId,Guid executionId,
        IReadOnlyList<CoopRideMember> members,Func<bool> stopped)
    {
        string source=Path.Combine(scripts,Script),dest=Path.Combine(scripts,script.Folder);
        if (!Directory.Exists(dest))
        {
            string stage=Path.Combine(scripts,".soullink-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                File.WriteAllBytes(Path.Combine(stage,"manifest.json"),script.Manifest);
                File.WriteAllBytes(Path.Combine(stage,"settings.json"),script.Settings);
                foreach(string name in new[]{"assets"})
                {
                    string original=Path.Combine(source,name);
                    if (!Directory.Exists(original) || !ValidPath(scripts,original)) return false;
                    string target=Path.Combine(stage,name);
                    Directory.CreateDirectory(target);
                    var options=new EnumerationOptions {RecurseSubdirectories=true,AttributesToSkip=FileAttributes.ReparsePoint,IgnoreInaccessible=false};
                    foreach(string path in Directory.EnumerateFiles(original,"*",options))
                    {
                        string copy=Path.Combine(target,Path.GetRelativePath(original,path));
                        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                        File.Copy(path,copy);
                    }
                }
                Directory.CreateDirectory(Path.Combine(stage,"records"));
                Directory.CreateDirectory(Path.Combine(stage,"targets"));
                File.WriteAllBytes(Path.Combine(stage,"main.js"),script.Main);
                if (!stopped()) return false;
                Directory.Move(stage,dest);
            }
            finally { if (Directory.Exists(stage)) Directory.Delete(stage,true); }
        }
        string js=Path.Combine(dest,"main.js");
        if (!ValidPath(scripts,js) || !File.ReadAllBytes(js).AsSpan().SequenceEqual(script.Main)) return false;
        var mine=members.Single(m=>m.Seat==ownSeat);
        string targets = Path.Combine(dest, "targets");
        if (mine.Position == 1 && (!ValidPath(scripts, targets) || !StageNameImages(targets, rideId, members, stopped))) return false;
        var info=new {myPosition=mine.Position.ToString(CultureInfo.InvariantCulture),soulLinkRosterProtocol=1,
            onlineInfo=new {gameName=mine.Name,uid=mine.Uid,targetRoom="sl-"+rideId.ToString("N"),notHost=mine.Position!=1,
                rideIdentifier=rideId.ToString("N"),executionIdentifier=executionId.ToString("N")},
            teamMembers=members.Select(m=>new {position=m.Position.ToString(CultureInfo.InvariantCulture),uid=m.Uid,username=m.Name})};
        string match=Path.Combine(dest,"匹配信息.json"),temp=match+"."+Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(info));
            if (!stopped() || (File.Exists(match) && !ValidPath(scripts,match))) return false;
            File.Move(temp,match,true);
            if (mine.Position == 1) RemovePriorNameImages(targets, rideId, stopped);
            return true;
        }
        finally { if(File.Exists(temp)) File.Delete(temp); }
    }

    private static bool StageNameImages(string targets, Guid rideId, IReadOnlyList<CoopRideMember> members, Func<bool> stopped)
    {
        var guests = members.Where(member => member.Position != 1).ToArray();
        if (guests.Any(member => member.NameImageBase64 is not { Length: > 0 and <= CoopRoleImage.MaxPngBytes })) return false;

        string destination = Path.Combine(targets, rideId.ToString("N"));
        string stage = Path.Combine(targets, ".staging-" + Guid.NewGuid().ToString("N"));
        if (!stopped()) return false;
        if (Directory.Exists(destination))
            return guests.All(member => SameImage(destination, member));

        Directory.CreateDirectory(stage);
        try
        {
            foreach (var member in guests)
            {
                if (!stopped() || !ValidPath(targets, stage)) return false;
                string file = Path.Combine(stage, ImageFileName(member.Position));
                using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(member.NameImageBase64!);
                stream.Flush(flushToDisk: true);
            }
            if (!stopped()) return false;
            Directory.Move(stage, destination);
            return guests.All(member => SameImage(destination, member));
        }
        finally
        {
            if (Directory.Exists(stage)) DeleteNameImages(targets, stage);
        }

        bool SameImage(string folder, CoopRideMember member)
        {
            string file = Path.Combine(folder, ImageFileName(member.Position));
            return File.Exists(file) && ValidPath(targets, file) &&
                new FileInfo(file).Length == member.NameImageBase64!.Length &&
                File.ReadAllBytes(file).AsSpan().SequenceEqual(member.NameImageBase64);
        }
    }

    private static void RemovePriorNameImages(string targets, Guid currentRide, Func<bool> stopped)
    {
        try
        {
            foreach (string folder in Directory.EnumerateDirectories(targets))
            {
                if (!stopped()) return;
                string name = Path.GetFileName(folder);
                if (name.StartsWith(".staging-", StringComparison.Ordinal)) name = name[9..];
                if (Guid.TryParseExact(name, "N", out var ride) && ride != currentRide)
                    DeleteNameImages(targets, folder);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ApplicationLog.Write("app", $"feature=coop_depart ride={currentRide:N} phase=clear_prior_screenshots error={error.GetType().Name}");
        }
    }

    private static void DeleteNameImages(string targets, string folder)
    {
        if (!ValidPath(targets, folder)) return;
        for (int position = 2; position <= 4; position++)
        {
            string file = Path.Combine(folder, ImageFileName(position));
            if (File.Exists(file) && ValidPath(targets, file)) File.Delete(file);
        }
        if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }

    private static string ImageFileName(int position) => position.ToString(CultureInfo.InvariantCulture) + ".png";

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
    private static bool IsRideScript(string? folder) => folder is
        Script or LegacyRideScript or PriorRideScript or GuestReadyRideScript or RideScript ||
        folder is not null && folder.Length == RideScriptPrefix.Length + RideScriptKeyLength &&
        folder.StartsWith(RideScriptPrefix, StringComparison.Ordinal) &&
        folder.AsSpan(RideScriptPrefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0;

    private static bool TryPrepare(byte[] bytes, Guid ownSeat,IReadOnlyList<CoopRideMember> members,string scriptFolder,out byte[] updated)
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
            scripts[0]["folderName"]=scriptFolder;
            settings["groupMode"]="使用JSON配置文件";
            settings["runningOrder"]="1";
            settings["yourIndex"]=mine.Position.ToString(CultureInfo.InvariantCulture);
            bool main = mine.Position == 1;
            settings["disableStrictMode"] = false;
            settings["runDebug"] = !main;
            settings["energySavingPlaceholder"] = !main;
            foreach(var member in members)
            {
                settings[$"p{member.Position}UID"]=member.Uid;
                settings[$"p{member.Position}Name"]=member.Name;
            }
            updated=SerializeGroup(group);
            return true;
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or FormatException or ArgumentException) {return false;}
    }
}
