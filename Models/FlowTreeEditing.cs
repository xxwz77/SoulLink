using System;
using System.Collections.Generic;
using System.Linq;

namespace SoulLink.Models;

internal static class FlowTreeEditing
{
    internal sealed record Tree(string Id, string Anchor, string? Remark, string[] NodeIds, bool Combined)
    {
        internal string Display => Remark ?? ("未命名 · " + Anchor[..Math.Min(6, Anchor.Length)]);
    }
    internal sealed record Projection(Tree[] Trees, string Error)
    {
        internal Tree? AtNode(string node) => Trees.FirstOrDefault(row => row.NodeIds.Contains(node, IdComparer));
    }
    internal sealed record Review(AutomationFlow Owner, string Revision, Tree Tree, string[] NodeLabels, int EdgeCount);
    internal sealed record Restore(AutomationFlow Owner, string Revision, bool Enabled,
        FlowNode[] Nodes, FlowEdge[] Edges, FlowEditorTree[]? Tags);

    private static readonly StringComparer IdComparer = StringComparer.OrdinalIgnoreCase;
    private const int MaxRemark = 64;
    internal const string CombinedError = "这组连线连通了原先独立的工作树。请先在画布双击有误的连接线，拆分后再选择。";

    // Reuse the same connectivity boundary the runtime uses for END latches. Several
    // legitimate entrances/ENDs are one tree; prior separate identities make a merged
    // component ambiguous and non-destructive. Never infer identity from name/coordinates.
    internal static Projection Read(AutomationFlow flow)
    {
        if (flow.Nodes == null || flow.Edges == null ||
            flow.Nodes.Any(n => n == null || string.IsNullOrWhiteSpace(n.Id)) ||
            flow.Nodes.Select(n => n.Id).Distinct(IdComparer).Count() != flow.Nodes.Count)
            return new([], "画布模块编号不完整或重复，无法安全选择工作树。");
        var order = flow.Nodes.Select((n, index) => (n.Id, index))
            .ToDictionary(x => x.Id, x => x.index, IdComparer);
        var ids = order.Keys.ToHashSet(IdComparer);
        if (flow.Edges.Any(e => e == null || e.From == null || e.To == null ||
                                !ids.Contains(e.From) || !ids.Contains(e.To)))
            return new([], "画布存在失效连线，修正后才能选择工作树。");
        var tags = flow.EditorTrees ?? [];
        if (tags.Any(t => t == null || !Guid.TryParseExact(t.Id, "N", out _) ||
                          string.IsNullOrWhiteSpace(t.AnchorNodeId)) ||
            tags.Select(t => t.Id).Distinct(IdComparer).Count() != tags.Count)
            return new([], "工作树标识无效或重复，未执行更改。");

        var byAnchor = tags.ToLookup(t => t.AnchorNodeId, IdComparer);
        var paths = PlcLogic.ConnectedPaths(flow);
        var visited = new HashSet<HashSet<string>>();
        var rows = new List<Tree>();
        foreach (var seed in flow.Nodes)
        {
            var path = paths[seed.Id];
            if (!visited.Add(path)) continue;
            var members = path.OrderBy(id => order[id]).Select(id => flow.Nodes[order[id]].Id).ToArray();
            var anchors = members.SelectMany(id => byAnchor[id]).ToArray();
            if (anchors.Length == 0)
                rows.Add(new Tree("draft:" + seed.Id, seed.Id, null, members, false));
            else
                foreach (var tag in anchors)
                    rows.Add(new Tree(tag.Id, tag.AnchorNodeId, ValidRemark(tag.Remark, out var note) ? note : null,
                        members, anchors.Length > 1));
        }
        return new(rows.ToArray(), "");
    }

    // Called only on an editor-owned draft before its clean baseline, and before
    // an already explicitly requested save. A legacy config isn't rewritten on open.
    internal static void Stabilize(AutomationFlow flow)
    {
        var projection = Read(flow);
        foreach (var row in projection.Trees.Where(t => IsProvisional(t.Id)))
            (flow.EditorTrees ??= []).Add(new FlowEditorTree(NewId(), row.Anchor, null));
    }

    internal static bool TryResolveRemark(AutomationFlow flow, string hint, out string? treeId, out string error)
    {
        treeId = null;
        if (!ValidRemark(hint, out var exact) || exact == null)
        {
            error = "请输入工作树的完整备注名称。"; return false;
        }
        var projection = Read(flow);
        if (projection.Error.Length != 0) { error = projection.Error; return false; }
        var matches = projection.Trees.Where(t => t.Remark != null && IdComparer.Equals(t.Remark, exact)).ToArray();
        error = matches.Length switch
        {
            0 => "当前画布没有同名工作树，请核对名称，或在下拉列表中手动选择。",
            1 => "",
            _ => "当前画布存在同名工作树，不会自动选择。请在下拉列表中核对模块后手动选择，或先改成不同名称。"
        };
        if (matches.Length != 1) return false;
        treeId = matches[0].Id;
        return true;
    }

    internal static bool TryRename(AutomationFlow flow, string treeId, string? raw, out string nextId, out string error)
    {
        nextId = treeId;
        if (!ValidRemark(raw, out var remark))
        {
            error = "备注最多 64 个字符，不可包含换行或不可见控制符。"; return false;
        }
        var projection = Read(flow);
        var tree = projection.Trees.SingleOrDefault(t => IdComparer.Equals(t.Id, treeId));
        if (tree == null)
        {
            error = projection.Error.Length > 0 ? projection.Error : "选中的工作树已变化，请重新选择。";
            return false;
        }
        error = "";
        var index = flow.EditorTrees?.FindIndex(tag => IdComparer.Equals(tag.Id, tree.Id)) ?? -1;
        if (index >= 0)
        {
            var tag = flow.EditorTrees![index];
            flow.EditorTrees[index] = tag with { Remark = remark };
        }
        else if (remark != null)
        {
            nextId = NewId();
            (flow.EditorTrees ??= []).Add(new FlowEditorTree(nextId, tree.Anchor, remark));
        }
        return true;
    }

    internal static bool TryReview(AutomationFlow flow, string id, out Review? review, out string error)
    {
        review = null;
        var projection = Read(flow);
        var tree = projection.Trees.SingleOrDefault(row => IdComparer.Equals(row.Id, id));
        if (tree == null)
        {
            error = projection.Error.Length > 0 ? projection.Error : "所选工作树已变化，请重新选择。"; return false;
        }
        var members = tree.NodeIds.ToHashSet(IdComparer);
        var labels = flow.Nodes.Where(n => members.Contains(n.Id)).Select(n =>
        {
            string suffix = n.Id[..Math.Min(n.Id.Length, 6)];
            return n.Type == FlowNodeType.TrigSchedule ? n.Title + " " + PlcSchedule.ClockText(n) + " · " + suffix
                : n.Title + " · " + suffix;
        }).ToArray();
        int edgeCount = flow.Edges.Count(e => members.Contains(e.From) && members.Contains(e.To));
        review = new Review(flow, FlowEdits.DefinitionOf(flow), tree, labels, edgeCount);
        error = tree.Combined ? CombinedError : "";
        return !tree.Combined;
    }

    internal static bool CanApply(AutomationFlow flow, Review review) =>
        ReferenceEquals(flow, review.Owner) && FlowEdits.DefinitionOf(flow) == review.Revision &&
        TryReview(flow, review.Tree.Id, out var now, out _) &&
        now!.Tree.NodeIds.SequenceEqual(review.Tree.NodeIds, IdComparer);

    // Operates on the isolated draft only. The explicit UI confirmation is outside this layer.
    internal static bool TryApply(AutomationFlow flow, Review review, out Restore? restore)
    {
        restore = null;
        if (!CanApply(flow, review)) return false;
        var ids = review.Tree.NodeIds.ToHashSet(IdComparer);
        var nodes = flow.Nodes.ToArray();
        var edges = flow.Edges.ToArray();
        var tags = flow.EditorTrees?.ToArray();
        var enabled = flow.Enabled;
        flow.Nodes = nodes.Where(n => !ids.Contains(n.Id)).ToList();
        flow.Edges = edges.Where(e => !ids.Contains(e.From) && !ids.Contains(e.To)).ToList();
        flow.EditorTrees = tags?.Where(tag => !ids.Contains(tag.AnchorNodeId)).ToList();
        if (flow.Nodes.Count == 0) flow.Enabled = false;
        restore = new Restore(flow, FlowEdits.DefinitionOf(flow), enabled, nodes, edges, tags);
        return true;
    }

    internal static bool CanUndo(AutomationFlow flow, Restore saved) =>
        ReferenceEquals(flow, saved.Owner) && FlowEdits.DefinitionOf(flow) == saved.Revision;

    internal static bool TryUndo(AutomationFlow flow, Restore saved)
    {
        if (!CanUndo(flow, saved)) return false;
        flow.Nodes = saved.Nodes.ToList();
        flow.Edges = saved.Edges.ToList();
        flow.EditorTrees = saved.Tags?.ToList();
        flow.Enabled = saved.Enabled;
        return true;
    }

    // Ordinary single-node delete is unchanged. Keep a note's durable identity if
    // the rest of its actual tree is unambiguously still one component. On a split
    // leave the orphaned tag inert rather than assigning a note to an arbitrary branch.
    internal static void AfterSingleNodeRemoved(AutomationFlow flow, Projection before, string gone)
    {
        if (flow.EditorTrees == null) return;
        var row = before.Trees.SingleOrDefault(t => IdComparer.Equals(t.Anchor, gone) && !t.Combined);
        if (row == null || IsProvisional(row.Id)) return;
        var survivors = row.NodeIds.Where(id => !IdComparer.Equals(id, gone)).ToHashSet(IdComparer);
        if (survivors.Count == 0)
        {
            flow.EditorTrees.RemoveAll(t => IdComparer.Equals(t.Id, row.Id)); return;
        }
        var successor = Read(flow).Trees.Where(t => t.NodeIds.Any(survivors.Contains)).ToArray();
        if (successor.Length != 1 || successor[0].Combined || !IsProvisional(successor[0].Id) ||
            !survivors.SetEquals(successor[0].NodeIds)) return;
        int index = flow.EditorTrees.FindIndex(t => IdComparer.Equals(t.Id, row.Id));
        if (index >= 0)
            flow.EditorTrees[index] = flow.EditorTrees[index] with { AnchorNodeId = successor[0].Anchor };
    }

    internal static string? ValidateSavedDeletion(AutomationFlow live, string expectedDefinition,
        IReadOnlySet<string> removed)
    {
        // Called inside the existing idle edit gate, not using stale draft runtime.
        if (FlowEdits.DefinitionOf(live) != expectedDefinition)
            return "原流程在预览之后已被修改。请关闭并重新打开，再检查要删除的工作树。";
        if (live.RunningActions.Any(x => removed.Contains(x.Key) && x.Value.IsUnconfirmed) ||
            live.ActionResults.Any(x => removed.Contains(x.Key) && x.Value.IsUnconfirmed))
            return "这棵工作树仍有结果待确认。请先对账，避免丢失执行记录；未保存任何删除。";
        return null;
    }

    private static bool ValidRemark(string? value, out string? note)
    {
        note = null;
        if (value == null) return true;
        if (value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) ||
            value.Trim().Length > MaxRemark) return false;
        if (value.Trim().Length > 0) note = value.Trim();
        return true;
    }

    private static bool IsProvisional(string id) => id.StartsWith("draft:", StringComparison.Ordinal);
    private static string NewId() => Guid.NewGuid().ToString("N");
}
