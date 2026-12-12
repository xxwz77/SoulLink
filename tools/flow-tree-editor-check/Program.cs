using System.IO;
using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Controls;
using SoulLink.Models;
using SoulLink.Services;
using SoulLink.Views;

static class FlowTreeEditorCheck
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    private static int _checks;
    private static AppConfig _config = null!;
    private static Account _account = null!;
    private static string _path = null!;
    private static readonly Assembly Product = typeof(FlowEditorWindow).Assembly;
    private static readonly Type Editing = Product.GetType("SoulLink.Models.FlowTreeEditing")!;
    private static readonly Type Edits = Product.GetType("SoulLink.Models.FlowEdits")!;
    private static readonly Type Plc = typeof(PlcLogic);
    private static readonly DateTime Now = DateTime.Now;

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            if (args.Length != 1) throw new ArgumentException("Expected new fixture config path");
            _path = Path.GetFullPath(args[0]);
            string temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath()) + Path.DirectorySeparatorChar;
            if (!_path.StartsWith(temp, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(_path).Equals("worktree-fixtures.json") ||
                !Path.GetDirectoryName(_path)!.Contains("SoulLink-FlowTrees-", StringComparison.Ordinal) ||
                File.Exists(_path))
                throw new ArgumentException("Refusing non-isolated fixture path");
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            Environment.SetEnvironmentVariable("SOULLINK_CONFIG", _path);
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/SoulLink;component/Theme/Styles.xaml", UriKind.Absolute)
            });
            _config = new AppConfig();
            _config.Settings.ShowFlowGuide = false;
            _account = new Account { Id = "synthetic-fixture-account", UserName = "fixture-never-login" };
            _config.Accounts.Add(_account);
            Check(ConfigStore.ConfigPath == _path, "real ConfigStore is directed only to disposable fixture");
            ConfirmSpokenTimeEdit();
            DuplicateNamesAndPreview();
            IndependentEndAndActualSave();
            CombinedComponentAndIdentity();
            ActiveGuardAndLastTree();
            LegacyAndMerge();
            JointPlanEditor();
            Console.WriteLine($"PASS {_checks}/{_checks} real-WPF control, draft, and isolated save checks; no app startup/session actions");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void ConfirmSpokenTimeEdit()
    {
        var source = Sample();
        source.Enabled = false;
        var editor = new FlowEditorWindow(source, _account, _config, isNew: true);
        try
        {
            var draft = Field<AutomationFlow>(editor, "_flow");
            var input = Field<TextBox>(editor, "NaturalInput");
            var preview = Field<TextBlock>(editor, "NaturalPreviewText");
            var confirm = Field<Button>(editor, "NaturalOpenButton");
            input.Text = "把五点改到五点半";
            Click(editor, "NaturalPreviewButton");
            Check(!confirm.IsEnabled && preview.Text.Contains("尚未保存"), "ordinary editor has no natural-language draft edit context");
            Call(editor, "ProtectNaturalDraft");
            Click(editor, "NaturalPreviewButton");
            var node = draft.FindNode("a-other")!;
            Check(confirm.IsEnabled && preview.Text.Contains("05:00:00 → 05:30:00") && node.Get("time") == "05:00",
                "preview names the exact old and new times on the real WPF draft without changing it");
            node.Set("time", "06:00");
            Click(editor, "NaturalOpenButton");
            Check(node.Get("time") == "06:00" && preview.Text.Contains("重新预览"),
                "changing a node after preview rejects the stale edit");
            node.Set("time", "05:00");
            Click(editor, "NaturalPreviewButton");
            Click(editor, "NaturalOpenButton");
            Check(node.Get("time") == "05:30:00" && draft.FindNode("a-main")!.Get("time") == "04:00" &&
                source.FindNode("a-other")!.Get("time") == "05:00" && !draft.Enabled && !File.Exists(_path),
                "confirmation changes a single isolated draft node with no save or execution");
        }
        finally { CloseDraft(editor); }
    }

    private static void DuplicateNamesAndPreview()
    {
        var live = Sample();
        var draftBefore = Definition(live);
        var e = Editor(live);
        var draft = Field<AutomationFlow>(e, "_flow");
        var picker = Field<ComboBox>(e, "TreePicker");
        var input = Field<TextBox>(e, "NaturalInput");
        var text = Field<TextBlock>(e, "NaturalPreviewText");
        Pick(e, "a-main");
        CanvasHighlighted(e, 5, "the real canvas highlights A's five nodes");
        var badges = Field<Dictionary<string,TextBlock>>(Field<FlowCanvas>(e, "Canvas"), "_treeBadges");
        Check(badges.Count == 2 && badges.Values.All(item => item.Text.Contains("晚间") && !item.IsHitTestVisible),
            "two display remarks annotate the actual WPF canvas without capturing node input");
        input.Text = "删除工作树「晚间」"; Click(e, "NaturalPreviewButton");
        Check(text.Text.Contains("存在同名") && Field<object?>(e, "_naturalTreeReview") == null,
            "duplicate 晚间 never guesses from the active highlighting");
        Check(picker.SelectedItem == Choice(e, "a-main"), "ambiguous text does not switch selection");
        Check(Definition(live) == draftBefore && draft.Nodes.Count == 8 && !File.Exists(_path),
            "ambiguous text performs no draft mutation or disk save");
        input.Text = "不要删除工作树「晚间」"; Click(e, "NaturalPreviewButton");
        Check(Field<object?>(e, "_naturalTreeReview") == null, "negated Chinese never yields a deletion plan");
        input.Text = "delete flow \"晚间\""; Click(e, "NaturalPreviewButton");
        Check(text.Text.Contains("整份自动化流程") && Field<object?>(e, "_naturalTreeReview") == null,
            "whole-flow intent cannot fall through to work tree deletion");
        Rename(e, "A 晚间");
        Check(live.EditorTrees![0].Remark == "晚间", "rename edits the draft only");
        input.Text = "delete work tree \"A 晚间\""; Click(e, "NaturalPreviewButton");
        var reviewed = Field<object?>(e, "_naturalTreeReview");
        Check(reviewed != null && text.Text.Contains("将移除：5 个模块，4 条连线") &&
            text.Text.Contains("04:00"), "actual typed English parser opens exact A review, including both entries and all edges");
        var direct = Review(e);
        Check(Equals(TreeId(reviewed!), TreeId(direct)), "manual selection and text review share the exact stable ID");
        var dialog = (Window)Call(e, "BuildTreeDeleteDialog", direct, "")!;
        var list = ((StackPanel)dialog.Content).Children.OfType<TextBox>().Single();
        Check(list.Text.Contains("04:00") && list.Text.Contains("05:00") &&
            list.Text.Split('\n').Length == 7, "real WPF confirmation lists all 5 modules, including both timed entries");
        var controls = ((StackPanel)dialog.Content).Children.OfType<StackPanel>().Single();
        Check(controls.Children.OfType<Button>().Count() == 2 &&
            controls.Children.OfType<Button>().First().IsCancel && controls.Children.OfType<Button>().First().IsDefault,
            "real WPF dialog defaults to cancel and offers a separate confirmation");
        Check(!Complete(e, reviewed!, false) && draft.Nodes.Count == 8 && !File.Exists(_path),
            "cancelling the same review event changes neither model nor disk");
        Rename(e, "早间");
        Check(Equals(TreeId(Review(e)), TreeId(direct)) && !Complete(e, direct, true) && draft.Nodes.Count == 8,
            "rename preserves stable ID and invalidates a confirmation made against the old mapping");
        var late = Review(e);
        draft.Edges.Add(new FlowEdge { From = "a-main", To = "b-last" });
        Check(!Complete(e, late, true) && draft.Nodes.Count == 8,
            "changing connectivity between preview/confirmation fails closed");
        draft.Edges.RemoveAt(draft.Edges.Count - 1);
        input.Text = "删除工作树「早间」并删除工作树「晚间」"; Click(e, "NaturalPreviewButton");
        Check(Field<object?>(e, "_naturalTreeReview") == null, "compound deletes are not quietly narrowed");
        CloseDraft(e);
    }

    private static void IndependentEndAndActualSave()
    {
        var live = Sample();
        var b = live.FindNode("b-last")!;
        CallStatic(Plc, "SetEndToday", live, b, Now, false);
        live.ScheduleFireCount["b-clock"] = 2;
        live.ScheduleCycleDay["b-clock"] = PlcLogic.DayKey(Now, 0);
        live.ScheduleLastTriggeredDay["b-clock"] = Now.Date;
        live.ActionResults["b-delay"] = new FlowActionResult { Ok = false, OutcomeUnknown = true };
        var bDay = live.EndLatchDays["b-last"];
        var e = Editor(live);
        Pick(e, "a-main");
        var before = Definition(Field<AutomationFlow>(e, "_flow"));
        Check(Complete(e, Review(e), true), "explicit canvas confirmation stages selected whole tree");
        var draft = Field<AutomationFlow>(e, "_flow");
        Check(live.Nodes.Count == 8 && !File.Exists(_path),
            "stage after confirm doesn't erase live configuration or persist");
        Check(draft.Nodes.Select(n => n.Id).SequenceEqual(new[] { "b-clock", "b-delay", "b-last" }) &&
            draft.Edges.Count == 2 && draft.EditorTrees!.Single().AnchorNodeId == "b-clock",
            "only selected A is removed; B timed trigger, edges and bookmark stay exact");
        Check(Field<Button>(e, "TreeUndoButton").IsEnabled, "actual undo affordance is available immediately");
        Click(e, "TreeUndoButton");
        Check(Definition(draft) == before && draft.Nodes.Count == 8, "undo restores node/edge order, notes and stable identity exactly");
        Pick(e, "a-main");
        Check(Complete(e, Review(e), true), "confirmation is independent of duplicate remark; same explicit selection allowed");
        Check(FlowValidator.Validate(draft, _config).HasError == false, "sibling graph still satisfies actual validator");
        Check(SaveDraft(e), "actual WPF SaveFlowAsync commits only after explicit save");
        ConfigStore.Flush();
        var saved = _config.Automations.Single();
        Check(saved.Edges.Count == 2 && saved.EndLatchDays["b-last"] == bDay &&
            PlcLogic.IsEndComplete(saved, saved.FindNode("b-last")!, Now),
            "saved sibling END keeps same 00:00 business-day latch when deleting 04:00 END tree");
        Check(saved.ScheduleFireCount["b-clock"] == 2 && saved.ScheduleLastTriggeredDay["b-clock"] == Now.Date,
            "daily schedule occurrence and count of sibling do not re-open or replay");
        Check(saved.ActionResults["b-delay"].OutcomeUnknown,
            "deleting A never loses sibling B's pending action outcome");
        using var doc = JsonDocument.Parse(File.ReadAllText(_path));
        var flow = doc.RootElement.GetProperty("Automations")[0];
        Check(flow.GetProperty("EditorTrees").GetArrayLength() == 1 &&
            flow.GetProperty("EditorTrees")[0].GetProperty("Remark").GetString() == "晚间" &&
            flow.GetProperty("Nodes").GetArrayLength() == 3, "actual serializer round-trip includes exact surviving bookmark and nodes");
        Check(!Field<Button>(e, "TreeUndoButton").IsEnabled, "draft undo cannot roll back a separately committed saved graph");
        CloseDraft(e);
    }

    private static void CombinedComponentAndIdentity()
    {
        var flow = Sample();
        var e = Editor(flow);
        var draft = Field<AutomationFlow>(e, "_flow");
        Pick(e, "a-main");
        var direct = Review(e);
        draft.Edges.Add(new FlowEdge { From = "a-main", To = "b-delay" });
        Call(e, "RefreshTreeChoices", (object?)null);
        var attempted = Review(e, false);
        var combined = (Window)Call(e, "BuildTreeDeleteDialog", attempted, "联系树冲突")!;
        var controls = ((StackPanel)combined.Content).Children.OfType<StackPanel>().Single();
        Check(controls.Children.OfType<Button>().Count() == 1 && !Complete(e, attempted, true) &&
            !Complete(e, direct, true) && draft.Nodes.Count == 8,
            "joined original trees keep shared descendant and refuse both old and ambiguous new review");
        Check(Field<TextBlock>(e, "TreeStatus").Text != "", "combined topology has accessible feedback");
        CloseDraft(e);
    }

    private static void ActiveGuardAndLastTree()
    {
        var live = Sample();
        live.ActionResults["a-delay"] = new FlowActionResult { Ok = false, Message = "结果待确认" };
        var e = Editor(live); Pick(e, "a-main");
        Check(!Complete(e, Review(e), true) && live.ActionResults.ContainsKey("a-delay"),
            "real live F3 continuity guard refuses deletion while its outcome is unknown");
        live.ActionResults.Clear();
        var r = Review(e);
        live.EditorTrees![0] = live.EditorTrees[0] with { Remark = "另一个编辑窗口" };
        Check(!Complete(e, r, true) && Field<AutomationFlow>(e, "_flow").Nodes.Count == 8,
            "another editor's live amendment also fences stale deletion before draft mutation");
        CloseDraft(e);

        live = Sample();
        live.Nodes.RemoveAll(n => n.Id.StartsWith("a-"));
        live.Edges.RemoveAll(n => n.From.StartsWith("a-"));
        live.EditorTrees!.RemoveAt(0);
        var only = Editor(live); Pick(only, "b-clock");
        Check(Complete(only, Review(only), true) && !Field<AutomationFlow>(only, "_flow").Enabled &&
            live.Enabled, "last tree removal disables only the draft before save");
        Check(SaveDraft(only), "explicit save can keep an empty canvas safely disabled");
        ConfigStore.Flush();
        var saved = _config.Automations.Single();
        Check(saved.Nodes.Count == 0 && saved.Edges.Count == 0 && !saved.Enabled,
            "no empty edited flow can remain enabled");
        CloseDraft(only);
    }

    private static void LegacyAndMerge()
    {
        var legacy = Sample(); legacy.EditorTrees = null;
        var editor = Editor(legacy);
        var draft = Field<AutomationFlow>(editor, "_flow");
        Check(draft.EditorTrees?.Count == 2 && legacy.EditorTrees == null &&
            !(bool)typeof(FlowEditorWindow).GetProperty("HasFlowEdits", Private)!.GetValue(editor)!,
            "legacy migration seeds an editor-only baseline without forcing persistence");
        var a = draft.EditorTrees![0];
        Pick(editor, a.AnchorNodeId); Rename(editor, "客制备注");
        Check(draft.EditorTrees[0].Id == a.Id && draft.EditorTrees[0].Remark == "客制备注",
            "remark is metadata, not identity");
        CloseDraft(editor);

        var one = Sample(); var two = Sample(); _config.Automations.Clear();
        _config.Automations.Add(one); _config.Automations.Add(two);
        var merge = CallStatic(Product.GetType("SoulLink.Services.WorkbenchMergeService")!, "CreateDraft",
            _config, new[] { one.Id, two.Id })!;
        var merged = (AutomationFlow)merge.GetType().GetProperty("Flow")!.GetValue(merge)!;
        Check(merged.EditorTrees?.Count == 4 && merged.EditorTrees.Select(t => t.Id).Distinct().Count() == 4 &&
            merged.EditorTrees.All(t => merged.FindNode(t.AnchorNodeId) != null),
            "actual Workbench merge preserves remarks with four new scoped identities and valid remapped anchors");
    }

    private static void JointPlanEditor()
    {
        Type Service(string name) => Product.GetType("SoulLink.Services." + name)!;
        var mergeService = Service("WorkbenchMergeService");
        var key = Activator.CreateInstance(Service("CoopMainOnlineKey"), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid())!;
        var settings = Activator.CreateInstance(Service("CoopMainOnlineSettings"), true, new TimeOnly(4, 0), 30, 0)!;
        var plan = (AutomationFlow)CallStatic(Service("CoopMainOnlinePlan"), "Create", key, _account.Id, settings, Now)!;
        var ordinary = Sample();
        // Sample includes an invalid legacy double END to exercise the deletion repair.
        ordinary.Nodes.RemoveAll(n => n.Id == "a-end2");
        ordinary.Edges.RemoveAll(e => e.To == "a-end2");
        _config.Automations.Clear();
        _config.Automations.AddRange([plan, ordinary]);
        var merge = CallStatic(mergeService, "CreateDraft", _config, new[] { plan.Id, ordinary.Id })!;
        var canvas = (AutomationFlow)merge.GetType().GetProperty("Flow")!.GetValue(merge)!;
        var editor = new FlowEditorWindow(canvas, _account, _config, isNew: true);
        try
        {
            Call(editor, "ReviewMerge", merge);
            var draft = Field<AutomationFlow>(editor, "_flow");
            Check(Field<Button>(editor, "RunNowButton").Visibility == Visibility.Collapsed &&
                Field<Button>(editor, "DeleteFlowButton").Visibility == Visibility.Collapsed &&
                !Field<ComboBox>(editor, "OwnerPicker").IsEnabled, "joint editor isolates account, run and delete commands");
            draft.Edges.Add(new FlowEdge { From = "coop-join", To = "b-delay" });
            Check(((FlowValidator.Report)Call(editor, "ValidateDraft")!).Issues.Any(i => i.IsError && i.Message.Contains("连线")),
                "joint editor rejects a cross-plan connection");
            draft.Edges.RemoveAt(draft.Edges.Count - 1);
            var saved = (AutomationFlow)Call(editor, "CommitFlowDraft")!;
            var companion = _config.Automations.Single(f => f.Id == ordinary.Id);
            Check(saved.Id == plan.Id && saved.FindNode("b-delay") == null && companion.FindNode("coop-join") == null &&
                CallStatic(mergeService, "Reopen", _config, companion) != null, "joint editor saves two separate definitions and can reopen them");
        }
        finally { CloseDraft(editor); }
    }

    private static AutomationFlow Sample()
    {
        var flow = new AutomationFlow { AccountId = _account.Id, Name = "隔离合成工作树", AutoName = false,
            EngineVersion = 2, LifecycleVersion = 1, Enabled = true };
        FlowNode T(string id, string time)
        {
            var n = N(id, FlowNodeKind.Trigger, FlowNodeType.TrigSchedule);
            n.Set("time", time); n.Set("hour", time[..2]); n.Set("minute", time[3..]); n.Set("mode", "daily");
            return n;
        }
        FlowNode N(string id, FlowNodeKind k, FlowNodeType t, int hour = 4) =>
            new() { Id = id, Kind = k, Type = t, DayBoundaryHour = hour, X = 40, Y = 110 };
        FlowEdge L(string from, string to) => new() { From = from, To = to };
        flow.Nodes.AddRange([T("a-main", "04:00"), T("a-other", "05:00"), N("a-delay", FlowNodeKind.Action, FlowNodeType.ActDelay),
            N("a-end1", FlowNodeKind.Terminate, FlowNodeType.ActEndFlow),
            N("a-end2", FlowNodeKind.Terminate, FlowNodeType.ActEndFlow), T("b-clock", "20:00"),
            N("b-delay", FlowNodeKind.Action, FlowNodeType.ActDelay), N("b-last", FlowNodeKind.Terminate, FlowNodeType.ActEndFlow, 0)]);
        flow.Edges.AddRange([L("a-main","a-delay"), L("a-other","a-delay"), L("a-delay","a-end1"),
            L("a-delay","a-end2"), L("b-clock","b-delay"), L("b-delay","b-last")]);
        flow.EditorTrees = [new(Guid.NewGuid().ToString("N"), "a-main", "晚间"), new(Guid.NewGuid().ToString("N"), "b-clock", "晚间")];
        flow.EnsurePlcModel();
        return flow;
    }

    private static bool SaveDraft(FlowEditorWindow editor)
    {
        var task = (Task<bool>)Call(editor, "SaveFlowAsync", false)!;
        if (!task.IsCompleted)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            task.GetAwaiter().OnCompleted(() => frame.Continue = false);
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }
        return task.GetAwaiter().GetResult();
    }

    private static FlowEditorWindow Editor(AutomationFlow source)
    {
        _config.Automations.Clear(); _config.Automations.Add(source);
        return new FlowEditorWindow(source, _account, _config);
    }
    private static void CloseDraft(FlowEditorWindow e)
    {
        typeof(FlowEditorWindow).GetField("_closeWithoutPrompt", Private)!.SetValue(e, true); e.Close();
    }
    private static object Choice(FlowEditorWindow e, string anchor) =>
        Field<ComboBox>(e, "TreePicker").Items.OfType<ComboBoxItem>()
            .Single(item => item.Tag!.GetType().GetProperty("Anchor")!.GetValue(item.Tag) as string == anchor);
    private static void Pick(FlowEditorWindow e, string anchor) =>
        Field<ComboBox>(e, "TreePicker").SelectedItem = Choice(e, anchor);
    private static void Rename(FlowEditorWindow e, string remark)
    {
        Field<TextBox>(e, "TreeRemark").Text = remark; Click(e, "TreeRenameButton");
    }
    private static object Review(FlowEditorWindow e, bool expected = true)
    {
        var row = ((ComboBoxItem)Field<ComboBox>(e, "TreePicker").SelectedItem).Tag;
        var id = row!.GetType().GetProperty("Id")!.GetValue(row);
        object?[] args = [Field<AutomationFlow>(e, "_flow"), id, null, null];
        bool ok = (bool)CallStatic(Editing, "TryReview", args)!;
        if (ok != expected || args[2] == null) throw new Exception("unexpected review: " + args[3]);
        return args[2]!;
    }
    private static object? TreeId(object review)
    {
        var row = review.GetType().GetProperty("Tree")!.GetValue(review);
        return row!.GetType().GetProperty("Id")!.GetValue(row);
    }
    private static bool Complete(FlowEditorWindow e, object review, bool accept)
    {
        object?[] args = [review, accept, null];
        return (bool)Call(e, "CompleteTreeReview", args)!;
    }
    private static void CanvasHighlighted(FlowEditorWindow e, int expected, string message) =>
        Check(Field<HashSet<string>>(Field<FlowCanvas>(e, "Canvas"), "_selectedTreeNodes").Count == expected, message);
    private static string Definition(AutomationFlow flow) => (string)CallStatic(Edits, "DefinitionOf", flow)!;
    private static void Click(FlowEditorWindow e, string button)
    {
        var control = Field<Button>(e, button);
        control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, control));
    }
    private static T Field<T>(object owner, string name) => (T)owner.GetType().GetField(name, Private)!.GetValue(owner)!;
    private static object? Call(object owner, string method, params object?[] args) =>
        owner.GetType().GetMethod(method, Private)!.Invoke(owner, args);
    private static object? CallStatic(Type type, string method, params object?[] args) =>
        type.GetMethod(method, Static)!.Invoke(null, args);
    private static void Check(bool pass, string message)
    {
        if (!pass) throw new Exception("FAIL " + message);
        ++_checks;
        Console.WriteLine("PASS " + message);
    }
}
