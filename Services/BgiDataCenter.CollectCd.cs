using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace SoulLink.Services;

public static partial class BgiDataCenter
{
    internal sealed record CollectionAccount(string Id, string User, string Caption, string? ScriptDirectory)
    {
        public string Label => Caption == User ? Caption : $"{Caption}（{User}）";
    }
    internal sealed record CollectionSource(CollectionAccount Account, string Script, string Profile, string Label)
    {
        internal string RecordDirectory => Path.Combine(Script, "record", Profile);
    }

    internal sealed record CollectionItem(string Name, long Count)
    {
        public Uri? Icon => CollectionIcons.Value.GetValueOrDefault(Name switch
        {
            "风晶蝶" or "冰晶蝶" or "水晶蝶" or "岩晶蝶" or "草晶蝶" or "雷晶蝶" or "晶矿虫" => "晶核",
            "红角蜥" or "蓝角蜥" or "绿角蜥" => "蜥蜴尾巴",
            "蓝鳍鲈鱼" or "黑背鲈鱼" or "黄金鲈鱼" => "鱼肉",
            "薄红蟹" or "海蓝蟹" or "太阳蟹" => "螃蟹",
            "泥蛙" or "蓝蛙" or "丛林树蛙" => "青蛙",
            "流沙鳗鳗" => "鳗肉",
            "蝴蝶" => "蝴蝶翅膀",
            "奇异的牙齿" => "奇异的「牙齿」",
            "烈焰花" => "烈焰花花蕊",
            "冰雾花" => "冰雾花花朵",
            _ => Name
        });
    }

    private static readonly Lazy<Dictionary<string, Uri>> CollectionIcons = new(() =>
    {
        var result = new Dictionary<string, Uri>(StringComparer.Ordinal);
        using var resource = typeof(BgiDataCenter).Assembly.GetManifestResourceStream("SoulLink.BgiInventoryCatalog.json");
        if (resource == null) return result;
        using var catalog = JsonDocument.Parse(resource);
        foreach (var entry in catalog.RootElement.GetProperty("icons").EnumerateObject())
            if (Uri.TryCreate(entry.Value.GetString(), UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
                (uri.Host is "act-upload.mihoyo.com" or "uploadstatic.mihoyo.com" or "upload-bbs.mihoyo.com"
                    or "webstatic.mihoyo.com" or "fastcdn.mihoyo.com" ||
                 uri.Host == "patchwiki.biligame.com" && uri.AbsolutePath.StartsWith("/images/ys/", StringComparison.Ordinal)))
                result[entry.Name] = uri;
        return result;
    });

    internal sealed record CollectionRoute(string Folder, string Name, DateTimeOffset? Until, bool Unknown,
        CollectionItem[]? ScriptPicks, int?[] Durations)
    {
        public int? DurationSec => Durations.FirstOrDefault();
        public long? DurationMs => DurationSec * 1000L;
        public bool Cooling(DateTimeOffset now) => Until >= now;
        public bool Ready(DateTimeOffset now) => !Unknown && !Cooling(now);
    }

    internal sealed record CollectionSnapshot(CollectionRoute[] Routes,
        Dictionary<string, CollectionItem[]> Days, string Notice, bool HasCd);

    private static readonly EnumerationOptions CollectionDirectories = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true
    };

    internal static CollectionSource[] CollectionSources(CollectionAccount account, CancellationToken token)
    {
        var sources = new List<CollectionSource>();
        IEnumerable<string> candidates;
        if (!string.IsNullOrWhiteSpace(account.ScriptDirectory))
        {
            if (!IsCollectionScript(account.ScriptDirectory)) return [];
            candidates = [account.ScriptDirectory];
        }
        else
        {
            var root = Get(account.User).RootPath;
            if (root.Length == 0) return [];
            var scripts = Path.Combine(root, "User", "JsScript");
            if (!Directory.Exists(scripts)) return [];
            candidates = Directory.EnumerateDirectories(scripts, "*", CollectionDirectories)
                .Where(s => Path.GetFileName(s).Equals("采集cd管理", StringComparison.OrdinalIgnoreCase)
                    || File.Exists(Path.Combine(s, "main.js")) && (Path.GetFileName(s).Contains("采集cd管理", StringComparison.OrdinalIgnoreCase)
                        || File.Exists(Path.Combine(s, "route-manager", "mappings.json"))))
                .OrderByDescending(s => File.Exists(Path.Combine(s, "main.js")))
                .ThenBy(s => s);
        }
        foreach (var script in candidates)
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileName(script);
            var records = Path.Combine(script, "record");
            var profiles = Directory.Exists(records)
                ? Directory.EnumerateDirectories(records, "*", CollectionDirectories).Order().ToArray() : [];
            bool direct = File.Exists(Path.Combine(records, "record.json")) || File.Exists(Path.Combine(records, "拾取记录.json"));
            if (direct || profiles.Length == 0) profiles = ["", .. profiles];
            foreach (string profile in profiles)
            {
                string label = profile.Length > 0 ? Path.GetFileName(profile) : direct ? "默认存档" : "暂无存档";
                if (!name.Equals("采集cd管理", StringComparison.OrdinalIgnoreCase)) label += " · " + name;
                sources.Add(new(account, script, Path.GetFileName(profile), label));
            }
        }
        return sources.ToArray();
    }

    internal static bool IsCollectionScript(string path) => Path.IsPathFullyQualified(path) &&
        (Directory.Exists(Path.Combine(path, "pathing")) || Directory.Exists(Path.Combine(path, "record")));

    // The caller owns this subscription only while the collection tab is visible.
    internal static IDisposable? WatchCollection(string script, Action invalidate)
    {
        if (!Directory.Exists(script)) return null;
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(script)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
            };
            bool Relevant(string? name) => name?.Split(Path.DirectorySeparatorChar, 2)[0] is string folder &&
                (folder.Equals("pathing", StringComparison.OrdinalIgnoreCase) || folder.Equals("record", StringComparison.OrdinalIgnoreCase));
            void Changed(object sender, FileSystemEventArgs e)
            {
                if (Relevant(e.Name) || e is RenamedEventArgs renamed && Relevant(renamed.OldName)) invalidate();
            }
            watcher.Created += Changed;
            watcher.Changed += Changed;
            watcher.Deleted += Changed;
            watcher.Renamed += Changed;
            watcher.Error += (_, _) => invalidate();
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            watcher?.Dispose();
            return null; // Periodic reconciliation still runs.
        }
    }

    private static CollectionItem[] CollectionItems(JsonElement record)
    {
        if (record.ValueKind != JsonValueKind.Object) return [];
        return record.EnumerateObject().Where(p => p.Name.Length != 0 && p.Value.ValueKind == JsonValueKind.Number &&
                p.Value.TryGetInt32(out int n) && n > 0)
            .Select(p => new CollectionItem(p.Name, p.Value.GetInt32())).OrderByDescending(p => p.Count).ToArray();
    }

    private static JsonElement Field(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) ? value : default;

    private static bool ReadCollectionFile(string path, List<string> notices, Action<JsonElement> read, CancellationToken token)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var json = JsonDocument.Parse(file);
            if (json.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException();
            foreach (var row in json.RootElement.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                read(row);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            notices.Add(Path.GetFileName(path) + " 未找到或无法读取");
            return false;
        }
    }

    internal static CollectionSnapshot ReadCollection(CollectionSource source, CancellationToken token)
    {
        var notices = new List<string>();
        var days = new Dictionary<string, CollectionItem[]>();
        var index = new Dictionary<string, (DateTimeOffset? Until, bool Unknown, CollectionItem[]? Picks, int?[] Durations)>(StringComparer.Ordinal);
        string cdFile = Path.Combine(source.RecordDirectory, "record.json");
        string picksFile = Path.Combine(source.RecordDirectory, "拾取记录.json");
        bool hasCd = File.Exists(cdFile), hasPicks = File.Exists(picksFile);
        if (!hasCd) notices.Add(hasPicks ? "暂无 CD 记录" : "仅路线，暂无采集存档");
        else if (!hasPicks) notices.Add("暂无拾取记录");
        bool loaded = hasCd && ReadCollectionFile(cdFile, notices, row =>
        {
            if (Field(row, "fileName") is not { ValueKind: JsonValueKind.String } file) return;
            string cd = Field(row, "cdTime").ToString();
            bool valid = DateTimeOffset.TryParse(cd, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var until);
            var history = Field(row, "history");
            var entry = history.ValueKind == JsonValueKind.Array && history.GetArrayLength() > 0
                ? history[history.GetArrayLength() - 1] : default;
            var last = Field(entry, "items");
            var durations = history.ValueKind == JsonValueKind.Array
                ? history.EnumerateArray().TakeLast(7).Reverse().Select(h =>
                {
                    var duration = Field(h, "durationSec");
                    return duration.ValueKind == JsonValueKind.Number && duration.TryGetInt32(out int seconds) && seconds >= 0
                        ? seconds : (int?)null;
                }).ToArray() : [];
            // Both epoch formats are used by the script for uninitialized routes.
            index[file.GetString()!] = (valid && until.Year > 1970 ? until : null, !valid && cd.Length != 0,
                last.ValueKind == JsonValueKind.Object ? CollectionItems(last) : null, durations);
        }, token);
        if (hasPicks) ReadCollectionFile(picksFile, notices, row =>
        {
            string date = Field(row, "date").ToString();
            if (DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                days[date] = CollectionItems(Field(row, "items"));
        }, token);

        var pathing = Path.Combine(source.Script, "pathing");
        var files = new List<(string Folder, string File, string Name)>();
        if (Directory.Exists(pathing))
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var path in Directory.EnumerateFiles(pathing, "*.json", options))
            {
                token.ThrowIfCancellationRequested();
                string file = Path.GetFileName(path);
                if (file.Equals("route-index.json", StringComparison.OrdinalIgnoreCase)) continue;
                string folder = Path.GetDirectoryName(Path.GetRelativePath(pathing, path))!.Replace('\\', '/');
                files.Add((folder, file, Path.GetFileNameWithoutExtension(file)));
            }
        }
        if (files.Count == 0) notices.Add("pathing 下未找到路线");
        if (loaded && files.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
            notices.Add("同名路线共用脚本记录");
        _ = CollectionIcons.Value;
        var routes = files.Select(f =>
        {
            var entry = index.GetValueOrDefault(f.File);
            return new CollectionRoute(f.Folder, f.Name, entry.Until, !loaded || entry.Unknown, entry.Picks, entry.Durations ?? []);
        }).OrderBy(r => r.Folder).ThenBy(r => r.Name).ToArray();
        return new(routes, days, string.Join(" · ", notices), loaded);
    }
}
