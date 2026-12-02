using System.Text.Json;
using SoulLink.Models;
using SoulLink.Services;

var now = new DateTime(2026, 11, 18, 12, 0, 0);
var accountA = new FlowLogSource("account-a", 11, new object());
var accountB = new FlowLogSource("account-b", 12, new object());
const string first = "[12:00:00.123] [INF] first log  \t";
const string second = "[12:00:00.400] [INF] second log  ";
var longLine = first + new string('x', 600) + " \t";
const string spaced = "[2026-11-18 12:00:00.123]  [INF]  first event  \t  ";
var parsed = new BgiLogBatch(spaced + "\r\n" + "  continuation  \r\r\n");
Require(parsed.Lines[0].OriginalText == spaced && parsed.TryWallTime(parsed.Lines[0].Timestamp, out var parsedTime) &&
    parsedTime == now.AddMilliseconds(123) && parsed.Lines[1].OriginalText == "  continuation  \r",
    "BGI parsing preserves timestamps, repeated spaces and trailing whitespace and removes only the CRLF delimiter");
Pass("BGI parser retains original whitespace in CRLF logs");

var opening = Trigger("opening", "first log");
var delay = Output("delay", FlowNodeType.ActDelay);
delay.Set("seconds", "5");
var delivery = Output("notify");
var delayed = Graph([opening, delay, delivery], [(opening, delay), (delay, delivery)]);
LogLineRef[] retained = [];
await Scan(delayed, now, node => ReadLog(delayed, node, retained, now, accountA));
retained = [new(1, now, "INF", first, longLine)];
Require((await Scan(delayed, now, node => ReadLog(delayed, node, retained, now, accountA))).Count == 0, "delay must not send early");
var restarted = JsonSerializer.Deserialize<AutomationFlow>(JsonSerializer.Serialize(delayed))!;
retained = [new(2, now.AddSeconds(3), "INF", "unrelated")];
var restartedCause = (await Scan(restarted, now.AddSeconds(5), node => ReadLog(restarted, node, retained, now.AddSeconds(5), accountA))).Single();
Require(restartedCause.HasLogTrigger && restartedCause.Logs.Count == 0, "a restarted round must not reconstruct old text from the live tail");
var delayedCause = (await Scan(delayed, now.AddSeconds(5), node => ReadLog(delayed, node, retained, now.AddSeconds(5), accountA))).Single();
Require(delayedCause.HasLogTrigger && new BgiLogTail([], 2, accountA.AccountId, accountA.Identity)
    .LinesForCause(accountA.AccountId, accountA.SessionId, delayedCause).SequenceEqual([longLine]), "exact consumed line survives delay, tail eviction and preview truncation");
Require((await Scan(delayed, now.AddSeconds(6), node => ReadLog(delayed, node, retained, now.AddSeconds(6), accountA))).Count == 0,
    "the consumed log is not carried into the next round");
Require(!JsonSerializer.Serialize(delayed).Contains(longLine, StringComparison.Ordinal), "causal text must not enter persisted runtime state");
Pass("delay retains the original explicit event without replaying it");

var firstTrigger = Trigger("first", "first log");
var secondTrigger = Trigger("second", "second log");
var output = Output("notify");
var join = Graph([firstTrigger, secondTrigger, output], [(firstTrigger, output), (secondTrigger, output)]);
await Scan(join, now, node => ReadLog(join, node, [], now, accountA));
LogLineRef[] lines = [new(1, now, "INF", first), new(2, now.AddMilliseconds(400), "INF", second)];
var joined = (await Scan(join, now.AddMilliseconds(500), node => ReadLog(join, node, lines, now.AddMilliseconds(500), accountA))).Single();
var exactTail = new BgiLogTail([], 2, accountA.AccountId, accountA.Identity);
Require(exactTail.LinesForCause(accountA.AccountId, accountA.SessionId, joined).SequenceEqual([first, second]), "multiple live log causes must preserve line order");
Require(exactTail.LinesForCause(accountA.AccountId, accountA.SessionId + 1, joined).Count == 0, "different session must not share logs");
Require(exactTail.LinesForCause(accountB.AccountId, accountA.SessionId, joined).Count == 0, "different account must not share logs");
Require((exactTail with { Source = new object() }).LinesForCause(accountA.AccountId, accountA.SessionId, joined).Count == 0,
    "replaced account source cannot use old events");
Pass("parallel active triggers preserve exact whitespace and isolate account, session and source");

var root = new FlowNode { Id = "choice", Kind = FlowNodeKind.Condition, Type = FlowNodeType.CondChoice, BranchMode = FlowBranchMode.Choice };
firstTrigger = Trigger("chosen", "first log", FlowLogicOp.AND);
secondTrigger = Trigger("missed", "second log", FlowLogicOp.AND);
output = Output("notify");
var choice = Graph([root, firstTrigger, secondTrigger, output],
    [(root, firstTrigger), (root, secondTrigger), (firstTrigger, output), (secondTrigger, output)]);
PlcSignal ReadChoice(FlowNode node, LogLineRef[] tail) => node == root ? true : ReadLog(choice, node, tail, now.AddMilliseconds(500), accountA);
await Scan(choice, now, node => ReadChoice(node, []));
var chosen = (await Scan(choice, now.AddMilliseconds(500), node => ReadChoice(node, lines))).Single();
Require(exactTail.LinesForCause(accountA.AccountId, accountA.SessionId, chosen).SequenceEqual([first]),
    "a matching log on the non-selected choice arm cannot enter a shared notification");
Pass("unselected choice arm is excluded at a shared executor");

var scheduled = new FlowNode { Id = "calendar", Kind = FlowNodeKind.Condition, Type = FlowNodeType.TrigSchedule };
scheduled.Set("time", "12:00:00");
scheduled.Set("catchUpSeconds", "10");
delay = Output("delay", FlowNodeType.ActDelay);
delay.Set("seconds", "5");
delivery = Output("notify");
var calendar = Graph([scheduled, delay, delivery], [(scheduled, delay), (delay, delivery)]);
var snapshot = new BgiLogTail([new(now.AddMilliseconds(-1), "INF", "previous second", 1),
    new(now.AddMilliseconds(123), "INF", "preview", 2, longLine, true),
    new(now.AddMilliseconds(999), "INF", second, 3),
    new(now, "", "unknown", 4, "unknown", false), new(now.AddSeconds(3), "INF", "actual scan second", 5),
    new(now.AddSeconds(8), "INF", "delivery second", 6)], 6, accountA.AccountId, accountA.Identity);
await Scan(calendar, now.AddSeconds(3), node => PlcSchedule.Sample(calendar, node, now.AddSeconds(3)),
    moment => [snapshot.Capture(moment, accountA.SessionId)]);
var catchUp = (await Scan(calendar, now.AddSeconds(8), node => PlcSchedule.Sample(calendar, node, now.AddSeconds(8)))).Single();
Require(!catchUp.HasLogTrigger && catchUp.TriggerTimes.Select(moment => moment.At).SequenceEqual([now]), "calendar catch-up and delay preserve the original scheduled second");
var evicted = snapshot with { Lines = [new(now.AddSeconds(8), "INF", "delivery second", 6)] };
Require(evicted.LinesForCause(accountA.AccountId, accountA.SessionId, catchUp).SequenceEqual([longLine, second]),
    "all original lines captured at the scheduled second survive tail eviction during a delay");
Require(evicted.LinesForCause(accountA.AccountId, accountA.SessionId + 1, catchUp).Count == 0,
    "a replacement live session cannot get earlier scheduled evidence");
var partial = snapshot with { Lines = snapshot.Lines.Take(2).ToArray() };
var partialCause = new FlowTriggerCause(false, [], [new(now, [partial.Capture(now, accountA.SessionId)])]);
Require(snapshot.LinesForCause(accountA.AccountId, accountA.SessionId, partialCause).SequenceEqual([longLine, second]),
    "late same-second lines merge with retained evidence without duplication");
Require(snapshot.LinesForCause(accountA.AccountId, accountA.SessionId, new(false, [], [new(now.AddSeconds(1))])).Count == 0,
    "a missing second must not borrow the closest logs");
Require(snapshot.LinesForCause(accountA.AccountId, accountA.SessionId, new(true, [], [new(now)])).Count == 0,
    "specified trigger with missing source must never fall back to timestamp matching");
Pass("scheduled catch-up, delayed delivery, exact seconds and missing evidence");

foreach (var kind in new[] { FlowNodeType.TrigManual, FlowNodeType.CondBgiRunning, FlowNodeType.TrigInterval })
{
    var contact = new FlowNode { Id = "start", Kind = FlowNodeKind.Condition, Type = kind };
    var notify = Output("notify");
    var flow = Graph([contact, notify], [(contact, notify)]);
    var actualTime = kind == FlowNodeType.TrigInterval ? now.AddSeconds(-3) : now;
    var cause = (await Scan(flow, now, _ => new PlcSignal(true)
    {
        TriggerAt = kind == FlowNodeType.TrigInterval ? actualTime : null,
    })).Single();
    Require(!cause.HasLogTrigger && cause.TriggerTimes.Select(moment => moment.At).SequenceEqual([actualTime]), $"{kind} retains its actual trigger time");
}
Pass("manual, state and interval routes provide trigger-time context");

static void Require(bool valid, string description)
{
    if (!valid) throw new InvalidOperationException(description);
}

static void Pass(string description) => Console.WriteLine("PASS " + description);

static FlowNode Trigger(string id, string pattern, FlowLogicOp logic = FlowLogicOp.LD)
{
    var node = new FlowNode { Id = id, Kind = FlowNodeKind.Condition, Type = FlowNodeType.TrigLogMatch, Logic = logic };
    node.Set("pattern", pattern);
    return node;
}

static FlowNode Output(string id, FlowNodeType type = FlowNodeType.ActSendThirdPartyNotification)
    => new() { Id = id, Kind = FlowNodeKind.Action, Type = type };

static AutomationFlow Graph(IEnumerable<FlowNode> nodes, IEnumerable<(FlowNode Source, FlowNode Target)> edges)
{
    var flow = new AutomationFlow();
    flow.Nodes.AddRange(nodes);
    foreach (var (source, target) in edges) flow.Edges.Add(new FlowEdge { From = source.Id, To = target.Id });
    return flow;
}

static PlcSignal ReadLog(AutomationFlow flow, FlowNode node, LogLineRef[] lines, DateTime now, FlowLogSource source)
    => LogLatch.Scan(flow, node, lines, lines.LastOrDefault().Seq, now, mutable: true, source);

static async Task<List<FlowTriggerCause>> Scan(AutomationFlow flow, DateTime now, Func<FlowNode, PlcSignal> read,
    Func<DateTime, IReadOnlyList<FlowTimedLogSnapshot>>? capture = null)
{
    var invoked = new List<FlowTriggerCause>();
    await PlcScanEngine.ScanWithCausesAsync(flow, node => Task.FromResult(read(node)), (_, cause) =>
    {
        invoked.Add(cause);
        return Task.FromResult(new FlowActionResult { Ok = true });
    }, trackCauses: true, now: now, snapshotAtTrigger: capture);
    return invoked;
}
