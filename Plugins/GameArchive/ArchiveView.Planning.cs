using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Engine = SoulLink.Services.GameArchiveEngine;

namespace SoulLink.Plugins.GameArchive;

internal sealed partial class ArchiveView : DockPanel
{
    private void RenderPlanning(string section)
    {
        switch (section)
        {
            case "plan": RenderMaterialPlan(); break;
            case "wishes": RenderWishForecast(); break;
            case "collections": RenderManualEntries(section, "收藏"); break;
            case "quests": RenderManualEntries(section, "任务"); break;
            case "challenges": RenderManualEntries(section, "挑战"); break;
            case "todos": RenderManualEntries(section, "待办"); break;
            default: throw new InvalidDataException("未知的游戏档案栏目。");
        }
    }

    private static TextBlock PlanningText(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 740,
        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 4, 9, 4)
    };

    private static TextBox PlanningInput(string value, int width = 64, int length = 10) => new()
    {
        Text = value, Width = width, MaxLength = length,
        MinHeight = 30, VerticalContentAlignment = VerticalAlignment.Center
    };

    private static FrameworkElement PlanningField(string title, Control input)
    {
        var field = new StackPanel { Margin = new Thickness(3, 1, 7, 5) };
        var label = PlanningText(title);
        System.Windows.Automation.AutomationProperties.SetName(input, title);
        field.Children.Add(label);
        field.Children.Add(input);
        return field;
    }

    private static int PlanningNumber(TextBox field, string name, int low, int high = int.MaxValue)
    {
        if (!int.TryParse(field.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value)
            || value < low || value > high)
            throw new InvalidDataException($"{name}需要 {low} 至 {high} 之间的整数。");
        return value;
    }

    private sealed record PlanningChoice(string Key, string Title)
    {
        public override string ToString() => Title;
    }

    private static ComboBox PlanningPicker(IEnumerable<PlanningChoice> choices, int width = 235)
    {
        var picker = new ComboBox
        {
            Width = width, MinHeight = 30, MaxDropDownHeight = 300,
            ItemsSource = choices.ToArray(), DisplayMemberPath = nameof(PlanningChoice.Title),
            SelectedValuePath = nameof(PlanningChoice.Key),
            IsTextSearchEnabled = true
        };
        VirtualizingPanel.SetIsVirtualizing(picker, true);
        VirtualizingPanel.SetVirtualizationMode(picker, VirtualizationMode.Recycling);
        return picker;
    }

    private void RenderManualEntries(string section, string title)
    {
        var file = _file ?? throw new InvalidDataException("请先选择游戏档案。");
        var entries = file.Data.Extras.GetValueOrDefault(section) ?? new List<Engine.Entry>();
        var lookup = entries.ToDictionary(e => e.Key, StringComparer.Ordinal);
        // GOOD may report a count without a collection total. A placeholder total is not a completion.
        static bool CountOnly(Engine.Entry e) => e.Key.StartsWith("gi:collection:", StringComparison.Ordinal)
            && e.Note == "已收集数量，档案未提供总数" && e.Target == Math.Max(1, e.Current);
        static string ProgressText(Engine.Entry e) => CountOnly(e) ? $"仅计数 {e.Current}" : $"{e.Current}/{e.Target}";
        int counted = entries.Count(CountOnly);
        int completed = entries.Count(e => !CountOnly(e) && e.Current >= e.Target);
        string counts = counted == 0 ? "" : $"  ·  仅计数 {counted} 条";
        Add(PlanningText($"{title}  ·  完成 {completed} / {entries.Count - counted}{counts}  ·  修改仅保存在当前档案，可随 GOOD 扩展栏目导出。"));
        var picker = PlanningPicker(entries.Select((e, i) =>
            new PlanningChoice(e.Key, $"{i + 1}. {e.Name}  ·  {ProgressText(e)}"))
            .Prepend(new PlanningChoice("", $"新增{title}")));
        var name = PlanningInput("", 200, 128);
        var current = PlanningInput("0", 90);
        var target = PlanningInput("1", 90);
        var note = PlanningInput("", 240, 1024);
        var save = ActionButton("新增", () => StoreAsync(false));
        var finish = ActionButton("标为完成", () => StoreAsync(true));
        var remove = ActionButton("删除记录", () =>
        {
            var selected = Selection();
            if (selected == null || !Confirm($"删除这条{title}记录「{selected.Name}」？"))
                return Task.CompletedTask;
            return SaveAsync(copy =>
            {
                if (copy.Data.Uid != file.Data.Uid || !copy.Data.Extras.TryGetValue(section, out var list)
                    || !list.Remove(selected))
                    throw new InvalidDataException("该记录已变化，请重新选择。");
            });
        });

        Engine.Entry? Selection() => picker.SelectedItem is PlanningChoice item ? lookup.GetValueOrDefault(item.Key) : null;

        Task StoreAsync(bool complete)
        {
            var selected = Selection();
            string label = name.Text.Trim(), memo = note.Text.Trim();
            if (label.Length is 0 or > 128 || memo.Length > 1024 || label.Any(char.IsControl) || memo.Any(char.IsControl))
                throw new InvalidDataException("请填写名称。名称最多 128 字，备注最多 1024 字，均不能含控制字符。");
            int count = PlanningNumber(current, "当前进度", 0);
            int goal = PlanningNumber(target, "目标", 1);
            if (selected != null && CountOnly(selected) && memo == selected.Note) memo = "";
            if (selected != null && selected.Key.StartsWith("gi:quest:", StringComparison.Ordinal)
                && memo == selected.Note && memo is "进行中" or "已完成")
                memo = complete || count >= goal ? "已完成" : "进行中";
            var value = new Engine.Entry(selected?.Key ?? Guid.NewGuid().ToString("N"), label,
                complete ? Math.Max(goal, count) : count, goal, memo);
            if (selected == null && entries.Any(e => e.Name == label)
                && !Confirm($"已存在同名{title}，仍要另存为新记录吗？")) return Task.CompletedTask;
            return SaveAsync(copy =>
            {
                if (copy.Data.Uid != file.Data.Uid) throw new InvalidDataException("档案已切换，请重新选择。");
                if (!copy.Data.Extras.TryGetValue(section, out var list)) copy.Data.Extras[section] = list = [];
                if (selected == null) list.Add(value);
                else
                {
                    int index = list.IndexOf(selected);
                    if (index < 0) throw new InvalidDataException("该记录已变化，请重新选择。");
                    list[index] = value;
                }
            });
        }

        picker.SelectionChanged += (_, _) =>
        {
            var entry = Selection();
            name.Text = entry?.Name ?? "";
            current.Text = (entry?.Current ?? 0).ToString(CultureInfo.InvariantCulture);
            target.Text = entry != null && CountOnly(entry) ? "" : (entry?.Target ?? 1).ToString(CultureInfo.InvariantCulture);
            note.Text = entry?.Note ?? "";
            save.Content = entry == null ? "新增" : "保存修改";
            remove.IsEnabled = entry != null;
        };
        picker.SelectedIndex = 0;
        Add(PlanningField("选择记录", picker), PlanningField("名称", name),
            PlanningField("当前进度", current), PlanningField("目标", target));
        Add(PlanningField("备注", note), save, finish, remove);
        ShowRows(entries.Select((e, i) =>
            $"{i + 1}. {(CountOnly(e) ? "收藏" : e.Current >= e.Target ? "已完成" : "进行中")}  ·  {e.Name}  ·  {ProgressText(e)}" +
            (e.Note.Length == 0 ? "" : $"  ·  {e.Note}")));
    }

    private static string PlanningGap(Engine.Gap gap) =>
        $"{gap.Name}  ·  目标 {gap.Target:N0}  ·  库存 {gap.Have?.ToString("N0") ?? "未知"}" +
        (gap.Craft == 0 ? "" : $"  ·  可合成 {gap.Craft:N0}") +
        $"  ·  缺口 {gap.Missing?.ToString("N0") ?? "未知"}" +
        (gap.Resin > 0 ? $"  ·  树脂约 {gap.Resin:N0}" : "") + $"  ·  {gap.Key}";

    private static Engine.Goal[] CombineGoals(Engine.Archive data, IEnumerable<Engine.Goal> goals)
    {
        var input = goals.ToArray();
        // Plan validates conflicting estimates and prevents overflow before any mutation.
        var totals = Engine.Plan(data, input);
        var costs = input.Where(g => g.ResinPerRun > 0).GroupBy(g => g.Key)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        return totals.Select(g => costs.TryGetValue(g.Key, out var cost)
            ? cost with { Target = g.Target } : new Engine.Goal(g.Key, g.Target)).ToArray();
    }

    private void RenderMaterialPlan()
    {
        var file = _file ?? throw new InvalidDataException("请先选择游戏档案。");
        var data = file.Data;
        var goals = CombineGoals(data, file.Goals);
        var gaps = Engine.Plan(data, goals);
        var owned = Engine.Rows(data, "characters").ToDictionary(c => c.Key, StringComparer.Ordinal);
        var characters = Engine.CharacterKeys().Concat(owned.Keys).Distinct(StringComparer.Ordinal)
            .OrderByDescending(owned.ContainsKey).ThenBy(Engine.Name, StringComparer.CurrentCulture)
            .Select(k => new PlanningChoice(k, $"{Engine.Name(k)}  ·  {k}"));
        var hero = PlanningPicker(characters);
        var ascension = PlanningInput("6", 54, 1);
        var normal = PlanningInput("8", 54, 2);
        var skill = PlanningInput("8", 54, 2);
        var burst = PlanningInput("8", 54, 2);
        var from = PlanningText("请选择角色。突破为 0–6 阶，基础天赋为 1–10 级。");
        hero.SelectionChanged += (_, _) =>
        {
            if (hero.SelectedItem is not PlanningChoice choice) return;
            from.Text = owned.TryGetValue(choice.Key, out var current)
                ? $"当前  ·  {current.Detail}。计算时自动补足天赋所需突破。"
                : "未导入此角色，按突破 0 阶、基础天赋 1/1/1 计算。";
        };

        if (_equipmentPlanKey is { } initial) hero.SelectedValue = initial;

        Task ReplaceGoals(Engine.Goal[] next) => SaveAsync(copy =>
        {
            if (copy.Data.Uid != data.Uid || !copy.Goals.SequenceEqual(file.Goals))
                throw new InvalidDataException("养成计划已变化，请重新选择。");
            if (next.Length > 2048) throw new InvalidDataException("计划最多保存 2048 项材料目标。");
            copy.Goals.Clear();
            copy.Goals.AddRange(next);
        });

        Add(PlanningField("角色", hero), PlanningField("突破", ascension), PlanningField("普攻", normal),
            PlanningField("战技", skill), PlanningField("爆发", burst), ActionButton("预览并追加", async () =>
            {
                if (hero.SelectedItem is not PlanningChoice choice) throw new InvalidDataException("请先选择角色。");
                var stage = PlanningNumber(ascension, "突破目标", 0, 6);
                int a = PlanningNumber(normal, "普攻", 1, 10), e = PlanningNumber(skill, "战技", 1, 10),
                    q = PlanningNumber(burst, "爆发", 1, 10);
                var added = Engine.CharacterGoals(data, choice.Key, stage, a, e, q);
                if (added.Length == 0) { from.Text = "角色已达到所选目标，无需追加材料。"; return; }
                var next = CombineGoals(data, goals.Concat(added));
                string preview = string.Join(Environment.NewLine, added.Select(g => $"{Engine.Name(g.Key)}  ×  {g.Target:N0}"));
                if (Confirm($"{choice.Title}  ·  新增材料\n{preview}\n\n将累加到现有目标，重复追加会重复计入。确认追加？"))
                    await ReplaceGoals(next);
            }));
        Add(from);

        var materials = Engine.MaterialKeys().Concat(Engine.Rows(data, "materials").Select(row => row.Key))
            .Concat(goals.Select(g => g.Key)).Distinct(StringComparer.Ordinal);
        var existing = goals.ToDictionary(g => g.Key, StringComparer.Ordinal);
        var material = PlanningPicker(materials.OrderByDescending(existing.ContainsKey)
            .ThenBy(Engine.Name, StringComparer.CurrentCulture)
            .Select(k => new PlanningChoice(k, $"{Engine.Name(k)}  ·  {k}")));
        var target = PlanningInput("", 94);
        var resin = PlanningInput("0", 74);
        var yieldField = PlanningInput("0", 84, 24);
        var remove = ActionButton("移除目标", () =>
        {
            if (material.SelectedItem is not PlanningChoice selected || !existing.ContainsKey(selected.Key))
                throw new InvalidDataException("请选择已添加的材料目标。");
            if (!Confirm($"从计划移除「{selected.Title}」的全部需求？")) return Task.CompletedTask;
            return ReplaceGoals(goals.Where(g => g.Key != selected.Key).ToArray());
        });
        remove.IsEnabled = false;
        material.SelectionChanged += (_, _) =>
        {
            var goal = material.SelectedItem is PlanningChoice c ? existing.GetValueOrDefault(c.Key) : null;
            target.Text = goal?.Target.ToString(CultureInfo.InvariantCulture) ?? "";
            resin.Text = (goal?.ResinPerRun ?? 0).ToString(CultureInfo.InvariantCulture);
            yieldField.Text = (goal?.YieldPerRun ?? 0).ToString(CultureInfo.InvariantCulture);
            remove.IsEnabled = goal != null;
        };
        Add(PlanningField("材料", material), PlanningField("总目标", target), PlanningField("每次树脂", resin),
            PlanningField("平均产出", yieldField), ActionButton("设置总目标", () =>
            {
                if (material.SelectedItem is not PlanningChoice selected) throw new InvalidDataException("请选择材料。");
                int amount = PlanningNumber(target, "材料目标", 1);
                int cost = PlanningNumber(resin, "每次树脂", 0);
                if (!double.TryParse(yieldField.Text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var output)
                    || !double.IsFinite(output) || output < 0 || (cost == 0) != (output == 0))
                    throw new InvalidDataException("树脂和平均产出应同时为正，或都填 0。小数用点分隔。");
                var updated = new Engine.Goal(selected.Key, amount, cost, output);
                return ReplaceGoals(CombineGoals(data, goals.Where(g => g.Key != selected.Key).Append(updated)));
            }), remove);
        Add(PlanningText("设置总目标会替换该材料的总需求。树脂与平均产出均填 0 时跳过估算。合成仅使用低阶材料扣除自身需求后的余量。"));
        if (gaps.Length > 0)
        {
            int unknown = gaps.Count(g => g.Missing == null);
            int unpriced = gaps.Count(g => g.Missing > 0 && g.Resin == null);
            long estimate = gaps.Sum(g => (long)(g.Resin ?? 0));
            string summary = $"{gaps.Length} 种材料  ·  已满足 {gaps.Count(g => g.Missing == 0)} 种  ·  缺少 {gaps.Count(g => g.Missing > 0)} 种";
            if (unknown > 0) summary += $"  ·  库存未知 {unknown} 种，请导入 GOOD 材料";
            if (estimate > 0) summary += $"  ·  已估算树脂约 {estimate:N0}";
            if (unpriced > 0) summary += $"  ·  {unpriced} 种缺料未估算树脂";
            Add(PlanningText(summary));
        }
        ShowRows(gaps.OrderBy(g => g.Missing == 0).ThenByDescending(g => g.Missing).Select(PlanningGap));
    }

    private void RenderWishForecast()
    {
        var file = _file ?? throw new InvalidDataException("请先选择游戏档案。");
        var data = file.Data;
        var pulls = PlanningInput("90", 80, 4);
        var pity = PlanningInput("", 70, 2);
        var targets = PlanningInput("1", 68, 2);
        var guarantee = new CheckBox
        {
            Content = "下一五星必为当期 UP", VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(5, 0, 10, 0)
        };
        var status = PlanningText("正在整理各卡池记录…");
        var result = PlanningText("");
        result.Visibility = Visibility.Collapsed;
        void InvalidateEstimate()
        {
            result.Text = "";
            result.Visibility = Visibility.Collapsed;
        }
        pulls.TextChanged += (_, _) => InvalidateEstimate();
        pity.TextChanged += (_, _) => InvalidateEstimate();
        targets.TextChanged += (_, _) => InvalidateEstimate();
        guarantee.Checked += (_, _) => InvalidateEstimate();
        guarantee.Unchecked += (_, _) => InvalidateEstimate();
        bool Active() => ReferenceEquals(file, _file) && status.IsDescendantOf(this);
        var calculate = ActionButton("估算概率", async () =>
        {
            int budget = PlanningNumber(pulls, "可用抽数", 0, 2520);
            int start = PlanningNumber(pity, "垫抽", 0, 89);
            int copies = PlanningNumber(targets, "目标数量", 1, 14);
            bool guaranteed = guarantee.IsChecked == true;
            var (_, guard) = Context();
            var values = await Task.Run(() => Engine.Predict(budget, start, guaranteed, copies));
            guard();
            if (!Active()) return;
            result.Visibility = Visibility.Visible;
            result.Text = $"角色活动池  ·  垫抽 {start}  ·  {(guaranteed ? "大保底" : "非大保底")}  ·  再抽 {budget} 次" +
                Environment.NewLine + string.Join("     ", values.Select(v =>
                    $"至少 {v.Target} 个  {ProbabilityLabel(v.Probability, budget >= v.GuaranteedAt)}  ·  最多 {v.GuaranteedAt} 抽"));
        });
        var copy = ActionButton("复制脱敏统计", async () =>
        {
            RequireRole();
            var (_, guard) = Context();
            var text = await Task.Run(() => Engine.Share(data));
            guard();
            if (!Active()) return;
            Clipboard.SetText(text);
            status.Text = "已复制各卡池统计，未包含 UID、记录编号、名称和时间。";
        });
        copy.IsEnabled = data.Wishes.Count > 0 || data.Ugc.Count > 0;
        Add(PlanningField("可用抽数", pulls), PlanningField("垫抽", pity), PlanningField("目标数量", targets),
            guarantee, calculate, copy);
        Add(PlanningText("仅估算角色活动祈愿。按第 74 抽起概率递增的近似模型计算，不含捕获明光。"));
        Add(result);
        // ScrollViewer content joins the visual tree only once the host template is applied.
        status.Loaded += StartHistory;
        Add(status);

        void StartHistory(object sender, RoutedEventArgs args)
        {
            status.Loaded -= StartHistory;
            if (Active()) _ = Execute(LoadHistoryAsync);
        }

        async Task LoadHistoryAsync()
        {
            var (_, guard) = Context();
            var (pools, rows) = await Task.Run(() =>
            {
                var stats = Engine.Summarize(data);
                var labels = stats.ToDictionary(p => p.Pool, p => p.Name, StringComparer.Ordinal);
                var list = new List<string>(data.Wishes.Count + stats.Length);
                foreach (var pool in stats)
                {
                    string line = $"{pool.Name}  ·  {pool.Total} 抽  ·  五星 {pool.Five}  ·  四星 {pool.Four}";
                    if (pool.Unknown > 0) line += $"  ·  星级未知 {pool.Unknown}";
                    if (pool.Limit > 0) line += pool.Pity < 0 ? "  ·  垫抽未知" : $"  ·  已垫 {pool.Pity} 抽";
                    if (pool.LastFive.Length > 0) line += $"  ·  最近五星 {pool.LastFive}";
                    if (pool.Average > 0) line += $"  ·  五星平均间隔 {pool.Average:0.##} 抽";
                    list.Add(line);
                }
                // Imported wishes are already stored in increasing time and numeric ID order.
                foreach (var wish in data.Wishes.AsEnumerable().Reverse())
                {
                    var label = labels.GetValueOrDefault(wish.Pool == "400" ? "301" : wish.Pool, wish.Pool);
                    string rank = wish.Rank == 0 ? "星级未知" : $"{wish.Rank} 星";
                    string name = wish.Name.Length == 0 ? wish.ItemId : wish.Name;
                    list.Add($"{wish.Time}  ·  {label}  ·  {rank}  ·  {name}  {wish.ItemType}");
                }
                return (stats, list);
            });
            guard();
            if (!Active()) return;
            var role = pools.FirstOrDefault(p => p.Pool == "301");
            if (role is { Pity: >= 0 and <= 89, Five: > 0 } && pity.Text.Length == 0 && !pity.IsKeyboardFocusWithin)
                pity.Text = role.Pity.ToString(CultureInfo.InvariantCulture);
            status.Text = pools.Length == 0
                ? "暂无祈愿记录。可手动填写垫抽和保底状态，或导入 UIGF 后查看统计。"
                : "角色活动池共用垫抽。统计仅依据导入记录，缺失历史可能影响结果，请核对垫抽和保底状态。";
            ShowRows(rows);
        }
    }

    private static string ProbabilityLabel(double value, bool certain) => value switch
    {
        <= 0 => "0%",
        >= 1 when certain => "100%",
        < 0.0001 => "<0.01%",
        > 0.9999 => ">99.99%",
        _ => value.ToString("P2", CultureInfo.CurrentCulture)
    };
}
