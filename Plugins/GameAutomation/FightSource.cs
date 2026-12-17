using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace SoulLink.CoopSeat;

// The caller supplies route geometry only. Resolve strategy text exclusively
// from this account's bound BGI, never from a path in a route or a job.
internal static class FightSource
{
    internal static FightScripts? ForRoute(byte[]? route, Func<string> boundPath, CancellationToken ct)
    {
        if (route == null || !FightScripts.Required(route)) return null;
        ct.ThrowIfCancellationRequested();
        return Read(boundPath(),ct);
    }

    private static FightScripts Read(string exe, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(exe) || !char.IsAsciiLetter(exe[0]) || exe[1]!=':' ||
            Path.GetDirectoryName(exe) is not { } root) throw new InvalidDataException("自动战斗需要绑定本机 BGI。");
        ExecutorFiles.Local(root);
        string user = Path.Combine(root,"User");
        ExecutorFiles.Local(user);
        var config = ExecutorFiles.Read(Path.Combine(user,"config.json"),8*1024*1024);
        int offset = config.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
        using var json = JsonDocument.Parse(config.AsMemory(offset),
            new JsonDocumentOptions {AllowDuplicateProperties=false, AllowTrailingCommas=true, CommentHandling=JsonCommentHandling.Skip});
        if (!json.RootElement.TryGetProperty("autoFightConfig",out var settings))
            throw new InvalidDataException("找不到 BGI 自动战斗配置。");
        // Direct file execution has no BGI scheduler party override.
        if (Flag(settings,"enableCombatTargeting",false) ||
            settings.TryGetProperty("actionSchedulerByCd",out var scheduler) && !string.IsNullOrWhiteSpace(scheduler.GetString()))
            throw new NotSupportedException("当前策略需要索敌或按冷却调度。");
        if (!Flag(settings,"fightFinishDetectEnabled",true) ||
            Flag(settings,"pickDropsAfterFightEnabled",true) || Flag(settings,"kazuhaPickupEnabled",true) ||
            Flag(settings,"qinDoublePickUp",false) || Flag(settings,"expBasedPickupEnabled",false))
            throw new NotSupportedException("当前战斗配置需要独立的结束判断或战后拾取，轻量执行器尚未实现该组合。");
        if (settings.TryGetProperty("finishDetectConfig",out var detect) &&
            (Flag(detect,"fastCheckEnabled",false) || Flag(detect,"rotateFindEnemyEnabled",false) ||
             Flag(detect,"skipFightEndCheckWhenEnemyVisible",false) || Flag(detect,"paimonEndCheckEnabled",false) ||
             Flag(detect,"isFirstCheck",false) || Flag(detect,"checkBeforeBurst",false) ||
             detect.TryGetProperty("blockCheckBeforeBattleSeconds",out var block) && block.GetDouble()!=0))
            throw new NotSupportedException("当前策略需要额外的索敌或战斗结束检测。");
        int timeout=settings.TryGetProperty("timeout",out var t) ? t.GetInt32() : 120;
        if (timeout is <1 or >1800) throw new InvalidDataException("自动战斗超时配置无效。");
        var name=settings.TryGetProperty("strategyName",out var n) ? n.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(name)) name="根据队伍自动选择";
        bool auto=name=="根据队伍自动选择" || name.StartsWith("auto:",StringComparison.OrdinalIgnoreCase);
        string path=Path.Combine(user,"AutoFight");
        ExecutorFiles.Local(path);
        var part=name=="根据队伍自动选择" ? "" : auto ? name[5..] : name;
        if (part.Length>0)
        {
            foreach (string segment in part.Split(['/', '\\']))
            {
                if (segment is "" or "." or ".." || segment.Trim()!=segment || segment.EndsWith('.') ||
                    segment.IndexOfAny(Path.GetInvalidFileNameChars())>=0) throw new InvalidDataException("战斗策略名称无效。");
                if (!Directory.Exists(path)) throw new InvalidDataException("战斗策略目录不存在。");
                ExecutorFiles.Local(path);
                path=Path.Combine(path,segment);
            }
        }
        string[] files;
        if (auto)
        {
            ExecutorFiles.Local(path);
            files=Directory.EnumerateFiles(path,"*.txt",new EnumerationOptions {
                AttributesToSkip=FileAttributes.ReparsePoint, RecurseSubdirectories=true, IgnoreInaccessible=false
            }).Take(257).Order(StringComparer.Ordinal).ToArray();
        }
        else
        {
            if (!path.EndsWith(".txt",StringComparison.OrdinalIgnoreCase))
            {
                if (path.EndsWith(".json",StringComparison.OrdinalIgnoreCase) || File.Exists(path+".json"))
                    throw new NotSupportedException("JSON 战斗策略需要独立执行器，不能改用同名文本。");
                path+=".txt";
            }
            files=[path];
        }
        if (files.Length is 0 or >256) throw new InvalidDataException("未找到文本战斗策略或策略数量超限。");
        int total=0;
        var scripts=new List<string>();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            byte[] text=ExecutorFiles.Read(file,65536);
            if ((total+=text.Length)>524288) throw new InvalidDataException("战斗策略超过任务大小限制。");
            scripts.Add(new UTF8Encoding(false,true).GetString(text).TrimStart('\uFEFF'));
        }
        string DelaySetting(string key,string fallback) => detect.ValueKind == JsonValueKind.Object &&
            detect.TryGetProperty(key,out var v) ? v.GetString() ?? fallback : fallback;
        return new(scripts.ToArray(),timeout,auto,DelaySetting("checkEndDelay","0.4;钟离,1.4;"),
            DelaySetting("beforeDetectDelay","0.4"));

        static bool Flag(JsonElement o,string key,bool fallback) => o.TryGetProperty(key,out var v) ? v.GetBoolean() : fallback;
    }
}
