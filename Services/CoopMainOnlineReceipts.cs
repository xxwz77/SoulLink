using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Models;
using SoulLink.Views;

namespace SoulLink.Services;

internal static partial class CoopMainOnlineRuntime
{
    // An in-memory review only. Nothing is inferred from launch, process or log state.
    // The caller passes this opaque instance back after explicit user confirmation.
    private sealed record PendingReceipt(Run Owner, object Login, AppConfig Config, CoopMainOnlineKey Key,
        CoopSelection Selection, Account Account, string AccountId, string UserName, AutomationFlow Flow,
        string Definition, FlowNode Node, string NodeId, FlowActionResult Pending, DateTime At,
        string Message, bool Unknown, FlowBgiRunReceipt? Evidence, DateTime? CompletedAt, bool RideObserved);

    // null means busy or unavailable. An empty array means there is nothing to review.
    internal static (object Ticket, string Title, DateTime At)[]? ReadPendingReceipts(
        CoopMainOnlineKey key, string accountId)
    {
        if (!key.IsValid || string.IsNullOrWhiteSpace(accountId) || !Available ||
            RemoteLink.CoopOwnerSession is not { } login || Volatile.Read(ref _current) is not { } run) return null;
        var cfg = App.Config;
        (object Ticket, string Title, DateTime At)[]? result = null;
        FlowRunner.TryEditIdleFlow(key.FlowId, () =>
        {
            if (!ReferenceEquals(cfg, App.Config) || !ReferenceEquals(run, Volatile.Read(ref _current)) ||
                !ReferenceEquals(login, RemoteLink.CoopOwnerSession) || run.Lifetime.IsCancellationRequested ||
                run.Access is not CoopPresenceAccess access) return;
            var plans = cfg.Automations.Where(f => f.Id == key.FlowId).Take(2).ToArray();
            if (plans.Length > 1) return;
            var flow = plans.FirstOrDefault();
            if (flow != null && flow.AccountId != accountId) return;
            // A new role may have no plan yet. Validate the same seat without creating a default flow.
            if (!TryTarget(run, key, accountId, flow == null ? CoopGroupTemplates.SoloName : SoloGroup(flow),
                out var seat, out var account) || !AccountScope.IsAllowed(account, cfg) ||
                cfg.Accounts.Count(a => a.Id == accountId) != 1) return;
            if (flow == null) { result = []; return; }
            if (!flow.RunningActions.Values.Any(action => action.IsUnconfirmed)) { result = []; return; }
            if (!CoopMainOnlinePlan.IsStandaloneSupported(flow)) return;

            var items = new List<(object, string, DateTime)>();
            var definition = FlowEdits.DefinitionOf(flow);
            foreach (var (id, pending) in flow.RunningActions)
            {
                if (!pending.IsUnconfirmed) continue;
                if (flow.FindNode(id) is not { Kind: FlowNodeKind.Action } node || node.Id != id ||
                    pending.At == default || flow.Nodes.Count(n => n.Id == id) != 1) return;
                var ticket = new PendingReceipt(run, login, cfg, key, seat, account, accountId, account.UserName,
                    flow, definition, node, id, pending, pending.At, pending.Message, pending.OutcomeUnknown,
                    pending.BgiRun, pending.BgiRun?.CompletedAt, pending.BgiRun?.RideObservedWhileWaiting == true);
                string task = CoopMainOnlinePlan.TaskName(node);
                items.Add((ticket, task.Length == 0 ? node.Title : node.Title + " · " + task, pending.At));
            }
            result = items.ToArray();
        });
        return result;
    }

    internal static async Task<bool> ResolvePendingReceiptAsync(object ticket, bool? executed, Func<bool> current)
    {
        if (ticket is not PendingReceipt review || executed == null || current == null || !current() ||
            !Available || TakeRun() is not { } run) return false;
        try
        {
            if (!ReferenceEquals(review.Owner, run) || !current()) return false;
            Task<bool>? save = null;
            // TryEditIdleFlow and ResolvePendingActionAsync acquire the same reentrant lock.
            // Keep the validation and Running.Add in one critical section. Await storage outside it.
            FlowRunner.TryEditIdleFlow(review.Key.FlowId, () =>
            {
                var cfg = review.Config;
                var flow = review.Flow;
                var receipt = review.Pending;
                if (!ReferenceEquals(cfg, App.Config) || !ReferenceEquals(run, Volatile.Read(ref _current)) ||
                    run.Lifetime.IsCancellationRequested || !ReferenceEquals(review.Login, RemoteLink.CoopOwnerSession) ||
                    flow.Id != review.Key.FlowId || flow.AccountId != review.AccountId ||
                    cfg.Automations.Count(f => f.Id == flow.Id) != 1 || !cfg.Automations.Contains(flow) ||
                    cfg.Accounts.Count(a => a.Id == review.AccountId) != 1 ||
                    !TryTarget(run, review.Key, review.AccountId, SoloGroup(flow), out var seat, out var account) ||
                    seat != review.Selection || !ReferenceEquals(account, review.Account) ||
                    account.UserName != review.UserName || !AccountScope.IsAllowed(account, cfg) ||
                    !ReferenceEquals(flow.FindNode(review.NodeId), review.Node) ||
                    review.Node.Kind != FlowNodeKind.Action || review.Definition != FlowEdits.DefinitionOf(flow) ||
                    !flow.RunningActions.TryGetValue(review.NodeId, out var actual) || !ReferenceEquals(actual, receipt) ||
                    !receipt.IsUnconfirmed || receipt.At != review.At || receipt.Message != review.Message ||
                    receipt.OutcomeUnknown != review.Unknown || !ReferenceEquals(receipt.BgiRun, review.Evidence) ||
                    receipt.BgiRun?.CompletedAt != review.CompletedAt ||
                    (receipt.BgiRun?.RideObservedWhileWaiting == true) != review.RideObserved) return;
                save = FlowRunner.ResolvePendingActionAsync(cfg, flow, review.NodeId, receipt, executed.Value);
            });
            return save != null && await save.ConfigureAwait(false);
        }
        finally { Release(run); }
    }
}
