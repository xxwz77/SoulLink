using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Plugins;
using ReadActions = System.Func<(string Id, string Title, string Description)[]>;
using RunAction = System.Func<string, string, System.Func<bool>, System.Threading.CancellationToken,
    System.Threading.Tasks.Task<(bool Ok, string Message)>>;

namespace SoulLink.Services;

internal static partial class FlowModuleActions
{
    // Resolve the editor's displayed entry without migrating the saved module ID or its parameters.
    internal static FlowNodeDef? EditorDefinition(FlowNode node, IReadOnlyList<FlowNodeDef> definitions)
    {
        var exact = definitions.FirstOrDefault(definition => definition.Matches(node));
        if (exact != null || node.ModuleAction is not { } key || node.Kind != FlowNodeKind.Action ||
            !FlowNodeCatalog.ValidModuleActionId(key.ModuleId) || !FlowNodeCatalog.ValidModuleActionId(key.ActionId) ||
            DesktopPlugins.Successor(key.ModuleId, key.ActionId) is not { } successor)
            return exact;

        bool choice = node.Params.ContainsKey(FlowNodeCatalog.ModuleChoiceKey);
        FlowNodeDef? found = null;
        foreach (var definition in definitions)
        {
            if (definition.Type != node.Type || definition.Kind != node.Kind ||
                definition.ModuleAction != (successor.Id, key.ActionId) || (definition.ModuleChoiceLabel != null) != choice)
                continue;
            if (found != null) return null;
            found = definition;
        }
        return found;
    }

    internal static IEnumerable<FlowNodeDef> Definitions()
    {
        var template = FlowNodeCatalog.Get(FlowNodeType.ActModuleAction)!;
        foreach (var module in DesktopPlugins.ActiveServiceModules())
        {
            if (ChoiceServices(module) is { } selected)
            {
                foreach (var action in selected.Actions)
                {
                    if (DesktopPlugins.Successor(module.Id, action.Id) != null) continue;
                    yield return new FlowNodeDef
                    {
                        Type = template.Type, Kind = template.Kind, Glyph = template.Glyph, Params = template.Params,
                        Title = action.Title, Desc = action.Description, ModuleAction = (module.Id, action.Id),
                        ModuleCategory = action.Category, ModuleChoiceLabel = action.Label
                    };
                }
            }
            if (ReadServices(module) is not { } services) continue;
            foreach (var action in services.Actions)
            {
                if (DesktopPlugins.Successor(module.Id, action.Id) != null) continue;
                yield return new FlowNodeDef
                {
                    Type = template.Type, Kind = template.Kind, Glyph = template.Glyph, Params = template.Params,
                    Title = action.Title, Desc = action.Description, ModuleAction = (module.Id, action.Id),
                };
            }
        }
    }

    private static ((string Id, string Title, string Description)[] Actions, RunAction Run)? ReadServices(
        ISoulLinkDesktopPlugin module)
    {
        try
        {
            if (module is not IServiceProvider services ||
                services.GetService(typeof(ReadActions)) is not ReadActions read ||
                services.GetService(typeof(RunAction)) is not RunAction run || read() is not { } actions) return null;
            var available = actions.GroupBy(action => action.Id, StringComparer.Ordinal)
                .Where(group => group.Count() == 1).Select(group => group.First())
                .Where(action => FlowNodeCatalog.ValidModuleActionId(action.Id) &&
                    FlowNodeCatalog.ValidModuleActionTitle(action.Title) &&
                    action.Description is { Length: <= 160 } && !action.Description.Any(char.IsControl)).ToArray();
            return (available, run);
        }
        catch (Exception error)
        {
            ApplicationLog.Write("app", $"feature=flow_module_action module={module.Id} phase=read_actions error={error.GetType().Name}");
            return null;
        }
    }

    internal static async Task<FlowActionResult> RunAsync(FlowNode node, string accountId, Func<bool> authorized,
        CancellationToken ct)
    {
        if (node.Params.ContainsKey(FlowNodeCatalog.ModuleChoiceKey))
            return await RunChoiceAsync(node, accountId, authorized, ct).ConfigureAwait(false);
        if (node.ModuleAction is not { } binding ||
            (DesktopPlugins.Successor(binding.ModuleId, binding.ActionId) ?? DesktopPlugins.GetActive(binding.ModuleId)) is not { } module ||
            ReadServices(module) is not { } services || !services.Actions.Any(action => action.Id == binding.ActionId))
            return new() { Message = "桌面模块动作当前不可用，请在模块仓库检查相应模块与功能开关。" };

        bool Current() => !ct.IsCancellationRequested && node.ModuleAction == binding && authorized() &&
            ReferenceEquals(DesktopPlugins.GetActive(module.Id), module);
        if (!Current()) return new() { Message = "流程或账号已变更，动作已取消。" };
        try
        {
            var result = await services.Run(binding.ActionId, accountId, Current, ct).ConfigureAwait(false);
            string message = result.Message is { Length: > 0 and <= 160 } && !result.Message.Any(char.IsControl)
                ? result.Message : result.Ok ? "模块动作已执行。" : "模块动作未执行。";
            return new() { Ok = result.Ok, Message = message };
        }
        catch (Exception error)
        {
            ApplicationLog.Write("app", $"feature=flow_module_action module={binding.ModuleId} action={binding.ActionId} account={accountId} error={error.GetType().Name}");
            return new() { OutcomeUnknown = true, Message = "桌面模块动作的执行结果待确认。" };
        }
    }
}
