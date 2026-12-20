using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using static SoulLink.Plugins.GameArchive.ArchiveCalendar;

namespace SoulLink.Plugins.GameArchive;

internal sealed partial class ArchiveView : DockPanel
{
    private static readonly (string Name, int Days)[] CalendarTemplates =
    [
        ("自定义", 0), ("日常", 1), ("委托", 1), ("树脂", 0), ("洞天", 1),
        ("纪行", 7), ("声望", 7), ("活动", 0), ("挑战", 0), ("版本", 0)
    ];

    private void RenderCalendar()
    {
        var file = _file;
        var owner = Session;
        var now = DateTime.UtcNow;
        var rows = file.Calendar.Select(item => (Item: item, State: At(item, now)))
            .OrderBy(r => r.State.Due ? 0 : r.State.Done ? 3 : r.State.Expired ? 2 : 1)
            .ThenBy(r => r.State.Deadline).ToArray();
        var edit = PlanningPicker(rows.Select((r, i) =>
            new PlanningChoice(r.Item.Id, $"{i + 1}. {r.Item.Name} · {r.State.Label}"))
            .Prepend(new PlanningChoice("", "新增日程")), 240);
        var template = new ComboBox { Width = 108, ItemsSource = CalendarTemplates.Select(t => t.Name).ToArray() };
        var name = PlanningInput("", 180, 64);
        var zone = new ComboBox { Width = 108, ItemsSource = Enumerable.Range(-12, 27).Select(Zone).ToArray() };
        var first = PlanningInput("", 150, 16);
        var repeat = new ComboBox { Width = 100, ItemsSource = new[] { "单次", "每日", "每周" } };
        var end = PlanningInput("", 115, 10);
        var notify = new CheckBox { Content = "到期提醒", VerticalAlignment = VerticalAlignment.Center };
        var filter = new DatePicker { Width = 148, ToolTip = "按每条日程的区服日期筛选重复计划" };
        bool loading = false;
        CalendarItem? Selected() => edit.SelectedIndex > 0 ? rows[edit.SelectedIndex - 1].Item : null;
        int Offset() => zone.SelectedIndex - 12;
        static int PeriodIndex(int days) => days == 7 ? 2 : days == 1 ? 1 : 0;
        static string Period(int days) => days == 7 ? "每周" : days == 1 ? "每日" : "单次";

        Task Commit(CalendarItem? before, CalendarItem? after)
        {
            if (!ReferenceEquals(file, _file) || Session != owner || RequireRole() != file.Data.Uid ||
                _sections.SelectedValue as string != "calendar")
                throw new InvalidDataException("会话或档案已切换，请重新选择日程。");
            return SaveAsync(copy =>
            {
                if (!ReferenceEquals(file, _file) || copy.Data.Uid != file.Data.Uid || copy.Revision != file.Revision)
                    throw new InvalidDataException("档案已变更，请刷新后重试。");
                ArchiveCalendar.Update(copy.Calendar, before, after);
            });
        }

        var save = ActionButton("新增日程", () =>
        {
            var before = Selected();
            var after = ArchiveCalendar.Create(before, (string)template.SelectedItem, name.Text, first.Text, Offset(),
                repeat.SelectedIndex switch { 1 => 1, 2 => 7, _ => 0 }, end.Text, notify.IsChecked == true);
            if (before?.CompletedUtc != null && after.CompletedUtc == null &&
                !Confirm("修改截止时间或重复周期会重置完成标记，是否继续？")) return Task.CompletedTask;
            return Commit(before, after);
        });
        var done = ActionButton("完成本次", () =>
        {
            var before = Selected();
            if (before == null) return Task.CompletedTask;
            var state = At(before, DateTime.UtcNow);
            if (state.Deadline != rows[edit.SelectedIndex - 1].State.Deadline)
                throw new InvalidDataException("日程已进入新周期，请刷新后再操作。");
            string action = state.Done ? "撤销完成" : "标为完成";
            if (!Confirm($"将「{before.Name}」{LocalTime(state.Deadline, before.Offset)} 这一期{action}？\n仅更新已保存的日程。"))
                return Task.CompletedTask;
            return Commit(before, before with { CompletedUtc = state.Done ? null : state.Deadline });
        });
        var remove = ActionButton("删除日程", () =>
        {
            var before = Selected();
            if (before == null || !Confirm($"从 UID {file.Data.Uid} 删除「{before.Name}」及其全部重复安排？"))
                return Task.CompletedTask;
            return Commit(before, null);
        });
        template.SelectionChanged += (_, _) =>
        {
            if (loading || template.SelectedIndex < 0) return;
            var preset = CalendarTemplates[template.SelectedIndex];
            if (name.Text.Length == 0 || CalendarTemplates.Any(x => x.Name == name.Text))
                name.Text = template.SelectedIndex == 0 ? "" : preset.Name;
            repeat.SelectedIndex = PeriodIndex(preset.Days);
        };
        repeat.SelectionChanged += (_, _) => end.IsEnabled = repeat.SelectedIndex > 0;
        edit.SelectionChanged += (_, _) =>
        {
            var item = Selected();
            loading = true;
            template.SelectedIndex = Math.Max(0, Array.FindIndex(CalendarTemplates, t => t.Name == item?.Category));
            name.Text = item?.Name ?? "";
            zone.SelectedIndex = (item?.Offset ?? Math.Clamp(file.Data.Timezone, -12, 14)) + 12;
            first.Text = LocalTime(item?.FirstUtc ?? DateTime.UtcNow.AddHours(1), Offset());
            repeat.SelectedIndex = PeriodIndex(item?.RepeatDays ?? 0);
            end.Text = item?.LastDay?.ToString(DateFormat, CultureInfo.InvariantCulture) ?? "";
            notify.IsChecked = item?.Notify ?? false;
            save.Content = item == null ? "新增日程" : "保存修改";
            done.IsEnabled = remove.IsEnabled = item != null;
            done.Content = item != null && At(item, now).Done ? "撤销完成" : "完成本次";
            loading = false;
        };
        edit.SelectedIndex = 0;

        void ShowCalendar()
        {
            if (!ReferenceEquals(file, _file) || _sections.SelectedValue as string != "calendar") return;
            DateOnly? day = filter.SelectedDate is DateTime selected ? DateOnly.FromDateTime(selected) : null;
            ShowRows(rows.Select((r, index) =>
            {
                var item = r.Item;
                var state = r.State;
                if (day is { } date)
                {
                    if (!OnDay(item, date)) return null;
                    var local = state.Deadline.AddHours(item.Offset);
                    if (date != DateOnly.FromDateTime(local))
                        return $"{index + 1}. 计划 · {item.Category} · {item.Name} · {Period(item.RepeatDays)}" +
                            $" · {date.ToString(DateFormat, CultureInfo.InvariantCulture)} {local.ToString("HH:mm", CultureInfo.InvariantCulture)} {Zone(item.Offset)}";
                }
                string next = state.Next is DateTime upcoming ? " · 下次 " + LocalTime(upcoming, item.Offset) : "";
                return $"{index + 1}. {state.Label} · {item.Category} · {item.Name} · {Period(item.RepeatDays)}" +
                    $" · 本次 {LocalTime(state.Deadline, item.Offset)} {Zone(item.Offset)}{next}" +
                    (item.Notify ? " · 提醒已开" : "");
            }).OfType<string>());
        }
        filter.SelectedDateChanged += (_, _) => ShowCalendar();
        Add(PlanningText("手动日历 · 仅保存在当前 UID。模板只预填名称和周期，截止时间请按区服填写，不读取游戏实时状态。"));
        Add(PlanningField("日程", edit), PlanningField("分类模板", template), PlanningField("名称", name),
            PlanningField("区服时区", zone));
        Add(PlanningField("首次截止 yyyy-MM-dd HH:mm", first), PlanningField("重复", repeat),
            PlanningField("结束日（含，可留空）", end), notify, save, done, remove);
        Add(PlanningField("按区服日期筛选", filter), ActionButton("全部日期", () =>
        {
            filter.SelectedDate = null;
            return Task.CompletedTask;
        }), PlanningText("日期筛选只匹配计划。完成与撤销针对本次截止，下一期自动重置。"));
        _status.Text = "勾选后，打开或刷新档案时显示 24 小时内已到期的未完成事项。逾期不再提醒。仅限页内提示。";
        ShowCalendar();
    }
}
