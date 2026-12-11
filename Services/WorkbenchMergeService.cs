using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SoulLink.Models;

namespace SoulLink.Services;

internal static class WorkbenchMergeService
{
    internal sealed record MergeDraft(AutomationFlow Flow, IReadOnlyDictionary<string, string> Definitions);

    internal static MergeDraft CreateDraft(AppConfig config, IReadOnlyCollection<string> sourceIds)
    {
        var ids = sourceIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sources = ResolveSources(config, ids);
        var drafts = sources.Select(FlowEdits.DraftOf).ToList();
        var definitions = sources.ToDictionary(flow => flow.Id, SourceDefinition, StringComparer.OrdinalIgnoreCase);
        var merged = new AutomationFlow
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = $"{sources[0].DisplayName} 等 {sources.Count} 个流程",
            AutoName = false,
            AccountId = sources[0].AccountId,
            Enabled = sources.All(flow => flow.Enabled && !flow.Paused),
            EngineVersion = 2,
            CreatedAt = DateTime.Now
        };
        double left = 36;
        foreach (var source in drafts)
        {
            if (source.Nodes.Count == 0) throw new InvalidOperationException($"「{source.DisplayName}」没有模块。");
            if (source.Nodes.Select(node => node.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != source.Nodes.Count)
                throw new InvalidOperationException($"「{source.DisplayName}」存在重复的模块编号。");
            var mappedIds = source.Nodes.ToDictionary(node => node.Id, node => CombinedId(merged.Id, source.Id, node.Id),
                StringComparer.OrdinalIgnoreCase);
            foreach (var tree in source.EditorTrees ?? [])
            {
                if (tree == null || !mappedIds.TryGetValue(tree.AnchorNodeId, out var anchor)) continue;
                // The merged canvas has its own IDs; do not reuse the source's deletion identity.
                (merged.EditorTrees ??= []).Add(new FlowEditorTree(
                    CombinedId(merged.Id, source.Id, "tree:" + tree.Id), anchor, tree.Remark));
            }
            double offsetX = left - source.Nodes.Min(node => node.X);
            double offsetY = 82 - source.Nodes.Min(node => node.Y);
            foreach (var node in source.Nodes)
            {
                node.Id = mappedIds[node.Id];
                node.X += offsetX;
                node.Y += offsetY;
                merged.Nodes.Add(node);
            }
            foreach (var edge in source.Edges)
            {
                if (!mappedIds.TryGetValue(edge.From, out var from) || !mappedIds.TryGetValue(edge.To, out var to))
                    throw new InvalidOperationException($"「{source.DisplayName}」存在失效的连线。");
                merged.Edges.Add(new FlowEdge { From = from, To = to, Branch = edge.Branch });
            }
            left = source.Nodes.Max(node => node.X) + 340;
        }
        return new(merged, definitions);
    }

    internal static AutomationFlow Commit(AppConfig config, AutomationFlow edited, MergeDraft merge)
    {
        if (!string.Equals(edited.AccountId, merge.Flow.AccountId, StringComparison.OrdinalIgnoreCase) || edited.Id != merge.Flow.Id)
            throw new InvalidOperationException("合并时需要保留所属会话，请重新打开合并窗口。");

        AutomationFlow? saved = null;
        if (!FlowRunner.TryEditIdleFlows(merge.Definitions.Keys, () =>
        {
            var sources = ResolveSources(config, merge.Definitions.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));
            foreach (var source in sources)
            {
                if (SourceDefinition(source) != merge.Definitions[source.Id])
                    throw new InvalidOperationException($"「{source.DisplayName}」的配置已改变，请重新选择后合并。");
                if (source.DelayUntil.Count > 0 || source.RunningActions.Count > 0)
                    throw new InvalidOperationException($"「{source.DisplayName}」还有未收尾的执行，请在本轮结束后合并。");
            }
            var result = FlowEdits.Commit(edited, null, DateTime.Now, null);
            result.Paused = false;
            result.PauseReason = "";
            CopyDailyState(result, sources);
            config.Automations.Add(result);
            foreach (var source in sources.Where(source => !source.Paused))
            {
                source.Paused = true;
                source.PauseReason = $"已合并到「{result.DisplayName}」";
            }
            saved = result;
        })) throw new InvalidOperationException("所选流程正在扫描或执行，请稍后保存。");
        return saved!;
    }

    private static void CopyDailyState(AutomationFlow result, List<AutomationFlow> sources)
    {
        var resultNodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.OrdinalIgnoreCase);
        var changedSchedules = new List<string>();
        foreach (var source in sources)
        {
            foreach (var original in source.Nodes)
            {
                string id = CombinedId(result.Id, source.Id, original.Id);
                if (!resultNodes.TryGetValue(id, out var node) || node.Type != original.Type) continue;
                if (node.Kind == FlowNodeKind.Terminate && node.DayBoundaryHour == original.DayBoundaryHour)
                {
                    string day = PlcLogic.EndLatchDay(source, original);
                    if (day.Length > 0) result.EndLatchDays[id] = day;
                }
                if (node.Type == FlowNodeType.TrigSchedule)
                {
                    if (!PlcSchedule.SameTiming(node, original))
                    {
                        changedSchedules.Add(id);
                        continue;
                    }
                }
                else if (node.Params.Count != original.Params.Count ||
                    original.Params.Any(param => node.Params.GetValueOrDefault(param.Key) != param.Value)) continue;
                if (source.ScheduleFireCount.TryGetValue(original.Id, out var fires)) result.ScheduleFireCount[id] = fires;
                if (source.ScheduleCycleDay.TryGetValue(original.Id, out var cycle)) result.ScheduleCycleDay[id] = cycle;
                if (source.ScheduleLastTriggeredDay.TryGetValue(original.Id, out var last)) result.ScheduleLastTriggeredDay[id] = last;
                if (source.ContactPulseAt.TryGetValue(original.Id, out var pulse)) result.ContactPulseAt[id] = pulse;
            }
        }
        if (result.EndNode is { } first) result.DailyLatchKey = result.EndLatchDays.GetValueOrDefault(first.Id) ?? "";
        var now = DateTime.Now;
        FlowEdits.ResetEditedSchedules(result, changedSchedules, now, commit: true);
        result.RunComplete = PlcLogic.IsDailyComplete(result, now);
    }

    private static List<AutomationFlow> ResolveSources(AppConfig config, IReadOnlySet<string> ids)
    {
        var sources = config.Automations.Where(flow => ids.Contains(flow.Id)).ToList();
        if (ids.Count < 2 || sources.Count != ids.Count)
            throw new InvalidOperationException("请选择至少两个仍存在的流程。");
        if (string.IsNullOrWhiteSpace(sources[0].AccountId) ||
            sources.Any(source => !FlowEdits.SameOwner(sources[0], source)))
            throw new InvalidOperationException("请选择同一会话下的流程。");
        return sources;
    }

    private static string CombinedId(string target, string source, string node)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{target}/{source}/{node}")).AsSpan(0, 16));

    private static string SourceDefinition(AutomationFlow flow)
        => (flow.Paused ? "paused:" : "") + FlowEdits.DefinitionOf(FlowEdits.DraftOf(flow));
}
