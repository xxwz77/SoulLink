using DescribeChoices = System.Func<(string Id,string Title,string Description,string Category,string Label)[]>;
using ReadChoices = System.Func<string,(string Id,string Title)[]>;
using ExecuteChoice = System.Func<string,string,string,System.Func<bool>,System.Threading.CancellationToken,System.Threading.Tasks.Task<(bool Ok,string Message)>>;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Plugins;

namespace SoulLink.Services;

internal static partial class FlowModuleActions
{
    // The host stores only an opaque choice ID. Each invocation resolves the
    // active signed provider again, so saved nodes cannot pin a retired module.
    private sealed record ChoiceApi((string Id,string Title,string Description,string Category,string Label)[] Actions,
        ReadChoices Read, ExecuteChoice Run);

    private static ChoiceApi? ChoiceServices(ISoulLinkDesktopPlugin module)
    {
        try
        {
            if (module is not IServiceProvider provider ||
                provider.GetService(typeof(DescribeChoices)) is not DescribeChoices describe ||
                provider.GetService(typeof(ReadChoices)) is not ReadChoices read ||
                provider.GetService(typeof(ExecuteChoice)) is not ExecuteChoice run) return null;
            var actions = describe().GroupBy(a => a.Id, StringComparer.Ordinal).Where(g => g.Count()==1)
                .Select(g=>g.Single()).Where(a=>FlowNodeCatalog.ValidModuleActionId(a.Id) &&
                    FlowNodeCatalog.ValidModuleActionTitle(a.Title) && FlowNodeCatalog.ValidModuleActionTitle(a.Category) &&
                    FlowNodeCatalog.ValidModuleActionTitle(a.Label) && a.Description is {Length:<=160} &&
                    !a.Description.Any(char.IsControl)).ToArray();
            return new(actions,read,run);
        }
        catch(Exception e)
        {
            ApplicationLog.Write("app",$"feature=flow_module_action module={module.Id} phase=choices error={e.GetType().Name}");
            return null;
        }
    }

    private static (string Id,string Title)[] Options(ChoiceApi api,string action) =>
        api.Read(action).GroupBy(x=>x.Id,StringComparer.Ordinal).Where(g=>g.Count()==1).Select(g=>g.Single())
            .Where(x=>FlowNodeCatalog.ValidModuleActionId(x.Id) && FlowNodeCatalog.ValidModuleActionTitle(x.Title)).ToArray();

    internal static (string Id,string Title)[] Options(FlowNode node)
    {
        try
        {
            if (node.ModuleAction is { } key &&
                (DesktopPlugins.Successor(key.ModuleId,key.ActionId) ?? DesktopPlugins.GetActive(key.ModuleId)) is { } module &&
                ChoiceServices(module) is { } api && api.Actions.Any(a=>a.Id == key.ActionId))
                return Options(api,key.ActionId);
        }
        catch(Exception e) { ApplicationLog.Write("app",$"feature=flow_module_action phase=options error={e.GetType().Name}"); }
        return [];
    }

    private static async Task<FlowActionResult> RunChoiceAsync(FlowNode node,string account,Func<bool> authorized,CancellationToken ct)
    {
        string option = node.Get(FlowNodeCatalog.ModuleChoiceKey);
        if (node.ModuleAction is not { } key || !FlowNodeCatalog.ValidModuleActionId(option))
            return new() { Message="请在自动化中指定要运行的项目。" };
        try
        {
            if ((DesktopPlugins.Successor(key.ModuleId,key.ActionId) ?? DesktopPlugins.GetActive(key.ModuleId)) is not { } module ||
                ChoiceServices(module) is not { } api || !api.Actions.Any(a=>a.Id==key.ActionId) ||
                !Options(api,key.ActionId).Any(o=>o.Id==option))
                return new() {Message="指定的模块或项目不可用，请重新选择。"};
            bool Current() => !ct.IsCancellationRequested && authorized() && node.ModuleAction == key &&
                node.Get(FlowNodeCatalog.ModuleChoiceKey)==option && ReferenceEquals(DesktopPlugins.GetActive(module.Id),module);
            if (!Current()) return new() {Message="动作已取消。"};
            var result = await api.Run(key.ActionId,option,account,Current,ct).ConfigureAwait(false);
            return new() {Ok=result.Ok,Message=result.Message is {Length:>0 and <=160} && !result.Message.Any(char.IsControl)
                ? result.Message : result.Ok ? "模块动作已完成。" : "模块动作未完成。"};
        }
        catch(OperationCanceledException) { return new() {Message="动作已取消。"}; }
        catch(Exception e)
        {
            ApplicationLog.Write("app",$"feature=flow_module_action module={key.ModuleId} phase=dispatch error={e.GetType().Name}");
            return new() {OutcomeUnknown=true,Message="模块动作执行结果待确认。"};
        }
    }
}
