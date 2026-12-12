using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SoulLink.Models;

namespace SoulLink.Services;

internal static class WorkbenchMergeService
{
    internal sealed record MergeDraft(AutomationFlow Flow, IReadOnlyDictionary<string, string> Definitions,
        string? CompanionId = null, bool Reopening = false)
    {
        internal bool Joint => CompanionId != null;
        internal bool Saved { get; set; }
        internal IEnumerable<string> ReservedIds => CompanionId == null ? Definitions.Keys : Definitions.Keys.Append(CompanionId);
    }

    // A shared canvas must not become a shared execution lifecycle. In particular a suspended
    // ride, a new daily round or an unavailable module must never reset or stall another tree.
    internal static MergeDraft? Reopen(AppConfig config, AutomationFlow ordinary)
    {
        if (ordinary.EditorPlanId is not { Length: > 0 } id || FlowNodeCatalog.BoundPlan(ordinary)) return null;
        var matches = config.Automations.Where(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length != 1 || !FlowEdits.SameOwner(matches[0], ordinary)) return null;
        var plan = matches[0];
        if (!plan.Id.StartsWith(FlowNodeCatalog.MainPlanPrefix, StringComparison.Ordinal) ||
            FlowValidator.Validate(plan).HasError) return null;
        return JointDraft(plan, [ordinary], true);
    }

    internal static MergeDraft CreateDraft(AppConfig config, IReadOnlyCollection<string> sourceIds)
    {
        var ids = sourceIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sources = ResolveSources(config, ids);
        if (sources.FirstOrDefault(FlowNodeCatalog.BoundPlan) is { } plan)
            return JointDraft(plan, sources.Where(source => source != plan).ToList(), false);
        return OrdinaryDraft(sources);
    }

    private static MergeDraft JointDraft(AutomationFlow plan, List<AutomationFlow> others, bool reopening)
    {
        var combined = FlowEdits.DraftOf(plan);
        var ordinary = others.Count == 1 ? FlowEdits.DraftOf(others[0]) : OrdinaryDraft(others).Flow;
        if (ordinary.Nodes.Count == 0 || ordinary.Nodes.Any(node => combined.FindNode(node.Id) != null))
            throw new InvalidOperationException("普通流程为空或与联机排程存在重复的模块编号，请分别编辑。");
        var offset = reopening ? 0 : Math.Max(0, combined.Nodes.Max(n => n.X) + 340 - ordinary.Nodes.Min(n => n.X));
        foreach (var node in ordinary.Nodes) node.X += offset;
        combined.Nodes.AddRange(ordinary.Nodes);
        combined.Edges.AddRange(ordinary.Edges);
        if (ordinary.EditorTrees != null) (combined.EditorTrees ??= []).AddRange(ordinary.EditorTrees);
        if (combined.EditorTrees?.GroupBy(tree => tree.Id, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1) == true)
            throw new InvalidOperationException("所选流程存在重复的工作树标识，请分别编辑。");
        var definitions = others.Append(plan).ToDictionary(flow => flow.Id, SourceDefinition, StringComparer.OrdinalIgnoreCase);
        return new(combined, definitions, ordinary.Id, reopening);
    }

    private static MergeDraft OrdinaryDraft(List<AutomationFlow> sources)
    {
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
        if (!FlowRunner.TryEditIdleFlows(merge.ReservedIds, () =>
        {
            var sources = ResolveSources(config, merge.Definitions.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));
            foreach (var source in sources)
            {
                if (SourceDefinition(source) != merge.Definitions[source.Id])
                    throw new InvalidOperationException($"「{source.DisplayName}」的配置已改变，请重新选择后合并。");
                if (source.DelayUntil.Count > 0 || source.RunningActions.Count > 0)
                    throw new InvalidOperationException($"「{source.DisplayName}」还有未收尾的执行，请在本轮结束后合并。");
            }
            if (merge.CompanionId is { } companion)
            {
                var plan = sources.Single(item => item.Id == edited.Id);
                var ordinary = sources.Where(item => item != plan).ToList();
                var (planDraft, otherDraft) = Split(edited, plan, companion, ordinary);
                var previous = ordinary.Count == 1 ? ordinary[0] : null;
                if (previous == null && config.Automations.Any(item => item.Id == companion))
                    throw new InvalidOperationException("合并目标已存在，请重新选择。");
                var now = DateTime.Now;
                var nextPlan = FlowEdits.Commit(planDraft, plan, now, null);
                var nextOther = FlowEdits.Commit(otherDraft, previous, now, null);
                nextOther.EditorPlanId = plan.Id;
                if (previous == null) CopyDailyState(nextOther, ordinary);
                config.Automations[config.Automations.IndexOf(plan)] = nextPlan;
                if (previous != null) config.Automations[config.Automations.IndexOf(previous)] = nextOther;
                else
                {
                    config.Automations.Add(nextOther);
                    foreach (var source in ordinary.Where(item => !item.Paused))
                    {
                        source.Paused = true;
                        source.PauseReason = $"已合并到「{nextOther.DisplayName}」";
                    }
                }
                saved = nextPlan;
                return;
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

    internal static (AutomationFlow Plan, AutomationFlow Ordinary) Split(AutomationFlow edited,
        AutomationFlow plan, string companion, List<AutomationFlow> others)
    {
        var bound = plan.Nodes.Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (edited.Edges.Any(edge => bound.Contains(edge.From) != bound.Contains(edge.To)))
            throw new InvalidOperationException("联机排程与普通工作树要独立运行，请移除两者之间的连线。");
        var left = FlowEdits.DraftOf(edited);
        var right = others.Count == 1 ? FlowEdits.DraftOf(others[0]) : new AutomationFlow
        {
            Id = companion, Name = $"{others[0].DisplayName} 等 {others.Count} 个流程",
            AutoName = false, AccountId = plan.AccountId, EngineVersion = 2,
            Enabled = others.All(f => f.Enabled && !f.Paused), CreatedAt = DateTime.Now
        };
        var canvas = FlowEdits.DraftOf(edited);
        right.Nodes = canvas.Nodes;
        right.Edges = canvas.Edges;
        right.EditorTrees = canvas.EditorTrees;
        Filter(left, true);
        Filter(right, false);
        if (FlowNodeCatalog.BoundPlan(right) || right.Nodes.Count == 0 || left.Nodes.Count != bound.Count)
            throw new InvalidOperationException("请保留独立的联机排程和普通工作树。联机任务请在大号排程中增减。");
        foreach (var draft in new[] { left, right })
        {
            var report = FlowValidator.Validate(draft);
            if (report.HasError) throw new InvalidOperationException(report.ToText());
        }
        return (left, right);

        void Filter(AutomationFlow flow, bool isPlan)
        {
            flow.Nodes.RemoveAll(node => bound.Contains(node.Id) != isPlan);
            flow.Edges.RemoveAll(edge => bound.Contains(edge.From) != isPlan);
            flow.EditorTrees?.RemoveAll(tree => bound.Contains(tree.AnchorNodeId) != isPlan);
        }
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
        if (ids.Count < 2 || sources.Count != ids.Count || sources.Select(item => item.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Count)
            throw new InvalidOperationException("请选择至少两个仍存在的流程。");
        if (string.IsNullOrWhiteSpace(sources[0].AccountId) ||
            sources.Any(source => !FlowEdits.SameOwner(sources[0], source)))
            throw new InvalidOperationException("请选择同一会话下的流程。");
        var plans = sources.Where(FlowNodeCatalog.BoundPlan).ToArray();
        if (plans.Length > 1 || plans.Any(plan => !plan.Id.StartsWith(FlowNodeCatalog.MainPlanPrefix, StringComparison.Ordinal)
            || FlowValidator.Validate(plan).HasError))
            throw new InvalidOperationException("一次只能合并一个完整的大号联机排程，请先核对角色绑定和任务。");
        if (sources.Any(item => item.EditorPlanId != null && item.EditorPlanId != plans.FirstOrDefault()?.Id &&
            config.Automations.Any(existing => existing.Id == item.EditorPlanId && FlowEdits.SameOwner(existing, item))))
            throw new InvalidOperationException("请同时选择关联的联机排程，避免丢失排程关系。");
        return sources;
    }

    private static string CombinedId(string target, string source, string node)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{target}/{source}/{node}")).AsSpan(0, 16));

    private static string SourceDefinition(AutomationFlow flow)
        => (flow.Paused ? "paused:" : "") + FlowEdits.DefinitionOf(FlowEdits.DraftOf(flow));
}
