using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal sealed class BgiDragonContinuation
{
    private const int MaxConfigBytes = 4 * 1024 * 1024;
    private static readonly JsonDocumentOptions ConfigOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };
    private static readonly byte[][] ResumeSignatures =
    [
        "get_NextTaskId"u8.ToArray(),
        "set_NextTaskId"u8.ToArray(),
        Encoding.Unicode.GetBytes("一条龙：任务将从"),
        Encoding.Unicode.GetBytes("未找到标记的任务"),
        "CreateOneDragonParamAsync"u8.ToArray(),
        "get_StartTaskId"u8.ToArray(),
        "set_StartTaskId"u8.ToArray(),
    ];

    private readonly byte[] _original;
    private readonly byte[] _marked;
    private int _launchClaimed;
    internal IReadOnlyList<string> RemainingNames { get; }

    private BgiDragonContinuation(byte[] original, byte[] marked, string[] remainingNames)
    {
        _original = original;
        _marked = marked;
        RemainingNames = remainingNames;
    }

    internal static BgiDragonContinuation Capture(Stream config, string name, string activeGroup)
    {
        byte[] original = ReadConfig(config);
        int bomLength = original.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) ? 3 : 0;
        using var json = JsonDocument.Parse(original.AsMemory(bomLength), ConfigOptions);
        var fields = Properties(json.RootElement, StringComparer.OrdinalIgnoreCase);
        if (!fields.TryGetValue("Name", out var nameField) || ReadText(nameField) != name)
            throw new InvalidDataException("一条龙配置名称与正在运行的名称不一致");
        if (!fields.TryGetValue("NextTaskId", out var marker) || marker.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("一条龙配置缺少有效的原生续跑标记");
        if (!fields.TryGetValue("TaskOrder", out var order) || order.ValueKind != JsonValueKind.Array
            || !fields.TryGetValue("TaskDefinitions", out var definitionsField)
            || !fields.TryGetValue("TaskEnabledList", out var enabledField))
            throw new InvalidDataException("一条龙配置缺少任务顺序、任务定义或启用状态");

        var definitions = Properties(definitionsField, StringComparer.Ordinal);
        var enabled = Properties(enabledField, StringComparer.Ordinal);
        var remaining = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? startId = null;
        foreach (var item in order.EnumerateArray())
        {
            if (ReadText(item) is not { Length: > 0 and <= 128 } id || !seen.Add(id)
                || !definitions.TryGetValue(id, out var definition) || ReadText(definition) is not { Length: > 0 } taskName
                || !enabled.TryGetValue(id, out var flag) || flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("一条龙包含重复编号、缺少任务名称或无效启用状态");

            if (string.Equals(taskName, activeGroup, StringComparison.Ordinal))
            {
                if (startId != null || !flag.GetBoolean())
                    throw new InvalidDataException("当前配置组在一条龙中重复出现或处于禁用状态");
                startId = id;
            }
            if (startId != null && flag.GetBoolean()) remaining.Add(taskName);
        }
        if (seen.Count != definitions.Count || seen.Count != enabled.Count)
            throw new InvalidDataException("一条龙任务定义和启用状态与任务顺序不一致");
        if (startId == null)
            throw new InvalidDataException("任务顺序中找不到当前配置组");

        string existingMarker = marker.GetString()!;
        if (existingMarker.Length != 0 && existingMarker != startId)
            throw new InvalidDataException("已设置其他一条龙起点，跳过自动恢复");
        byte[] marked = existingMarker == startId ? original : SetMarker(original, bomLength, startId);
        return new BgiDragonContinuation(original, marked, remaining.ToArray());
    }

    internal static bool SupportsNativeResume(Stream image, CancellationToken ct)
    {
        // 旧版直接按 NextTaskId 截取任务；新版将它传给执行器的 StartTaskId。
        var found = new bool[ResumeSignatures.Length];
        int overlap = ResumeSignatures.Max(signature => signature.Length) - 1;
        byte[] buffer = new byte[128 * 1024 + overlap];
        int keep = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int count = image.Read(buffer.AsSpan(keep));
            if (count == 0) return false;
            var chunk = buffer.AsSpan(0, keep + count);
            for (int i = 0; i < found.Length; i++)
                if (!found[i]) found[i] = chunk.IndexOf(ResumeSignatures[i]) >= 0;
            if (found[0] && found[1] && ((found[2] && found[3]) || (found[4] && found[5] && found[6])))
                return true;
            keep = Math.Min(overlap, chunk.Length);
            chunk[^keep..].CopyTo(buffer);
        }
    }

    internal void Arm(string path)
    {
        using var current = OpenForReplace(path);
        if (!ReadConfig(current).AsSpan().SequenceEqual(_original))
            throw new InvalidDataException("一条龙配置在更新期间发生变化，已跳过任务恢复");
        if (!ReferenceEquals(_original, _marked)) Replace(path, _marked);
    }

    internal async Task<T> LaunchOnceAsync<T>(string path, Func<Task<T>> launch, Func<T, bool> created,
        Func<bool> stillStopped)
    {
        if (Interlocked.Exchange(ref _launchClaimed, 1) != 0)
            throw new InvalidOperationException("这次更新的一条龙恢复已尝试启动，请查看目标会话。");
        try { Arm(path); }
        catch
        {
            Volatile.Write(ref _launchClaimed, 0);
            throw;
        }

        bool processCreated = false;
        try
        {
            var result = await launch().ConfigureAwait(false);
            processCreated = created(result);
            return result;
        }
        finally
        {
            if (!processCreated && stillStopped()) TryRollback(path);
        }
    }

    internal bool TryRollback(string path)
    {
        if (ReferenceEquals(_original, _marked)) return false;
        using var current = OpenForReplace(path);
        if (!ReadConfig(current).AsSpan().SequenceEqual(_marked)) return false;
        Replace(path, _original);
        return true;
    }

    private static Dictionary<string, JsonElement> Properties(JsonElement value, StringComparer comparer)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("一条龙配置格式无效");
        var properties = new Dictionary<string, JsonElement>(comparer);
        foreach (var field in value.EnumerateObject())
            if (!properties.TryAdd(field.Name, field.Value))
                throw new InvalidDataException("一条龙配置字段重复");
        return properties;
    }

    private static string? ReadText(JsonElement element) => element.ValueKind == JsonValueKind.String
        ? element.GetString() : null;

    private static byte[] SetMarker(byte[] original, int bomLength, string startId)
    {
        // 只替换根节点的一个字符串，保留其他字段、格式和用户原有设置。
        var reader = new Utf8JsonReader(original.AsSpan(bomLength), new JsonReaderOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1
                || !string.Equals(reader.GetString(), "NextTaskId", StringComparison.OrdinalIgnoreCase)) continue;
            if (!reader.Read() || reader.TokenType != JsonTokenType.String) break;
            int start = checked(bomLength + (int)reader.TokenStartIndex);
            int end = checked(bomLength + (int)reader.BytesConsumed);
            byte[] value = JsonSerializer.SerializeToUtf8Bytes(startId);
            byte[] result = new byte[original.Length - (end - start) + value.Length];
            original.AsSpan(0, start).CopyTo(result);
            value.CopyTo(result.AsSpan(start));
            original.AsSpan(end).CopyTo(result.AsSpan(start + value.Length));
            return result;
        }
        throw new InvalidDataException("找不到一条龙续跑标记");
    }

    private static byte[] ReadConfig(Stream stream)
    {
        if (stream.Length is <= 0 or > MaxConfigBytes) throw new InvalidDataException("一条龙配置文件大小无效");
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data;
    }

    private static FileStream OpenForReplace(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    private static void Replace(string path, byte[] content)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(path)!, ".soullink-resume-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            File.Replace(temporary, path, destinationBackupFileName: null);
        }
        finally
        {
            try { File.Delete(temporary); } catch (IOException) { }
        }
    }
}
