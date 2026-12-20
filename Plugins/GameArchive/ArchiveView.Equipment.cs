using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Controls;
using Engine = SoulLink.Services.GameArchiveEngine;

namespace SoulLink.Plugins.GameArchive;

internal sealed partial class ArchiveView
{
    private string? _equipmentPlanKey;
    private sealed record EquipmentChoice(string Title, string? Key = null, bool? Equipped = null);

    private async Task RenderEquipmentAsync(string section)
    {
        var file = _file;
        var uid = file.Data.Uid;
        var owner = Session;
        var revision = file.Revision;
        var (_, guard) = Context();
        void Verify()
        {
            guard();
            if (!ReferenceEquals(file, _file) || Session != owner || _file.Revision != revision
                || _file.Data.Uid != uid || _sections.SelectedValue as string != section)
                throw new InvalidDataException("档案已变化，请重新选择。");
        }

        var index = await Task.Run(() => new Engine.EquipmentIndex(file.Data));
        Verify();
        bool characters = section == "characters";
        bool artifacts = section == "artifacts";
        var equipment = artifacts ? index.Artifacts : index.Weapons;
        var choices = new List<EquipmentChoice> { new(characters ? "全部角色" : "全部装备") };
        if (!characters)
        {
            choices.Add(new("已装备", Equipped: true));
            choices.Add(new("未装备", Equipped: false));
        }
        var keys = characters ? index.Characters.Select(c => c.Key) : index.Owners;
        choices.AddRange(keys.Select(key => new EquipmentChoice($"{Engine.Name(key)}  ·  {key}", key)));
        var picker = new ComboBox
        {
            Width = 225, MinHeight = 30, MaxDropDownHeight = 300, ItemsSource = choices,
            DisplayMemberPath = nameof(EquipmentChoice.Title), IsTextSearchEnabled = true, SelectedIndex = 0
        };
        var sort = new CheckBox { Content = "双暴从高到低", VerticalAlignment = System.Windows.VerticalAlignment.Center };
        var summary = PlanningText("");
        var explanation = PlanningText("双暴分 = 暴击率 × 2 + 暴击伤害，按百分数的数值计算。只计已激活的圣遗物副词条，不计主词条，不代表综合强度。");
        string[] lines = [];
        Engine.Loadout? current = null;
        int mode = 0;
        static Button ButtonFor(string title) => new() { Content = title, Padding = new System.Windows.Thickness(12, 5, 12, 5) };
        var primary = ButtonFor("返回列表");
        var gear = ButtonFor("查看穿戴");
        var wishes = ButtonFor("祈愿取得");
        var plan = ActionButton("养成计划", async () =>
        {
            Verify();
            RequireRole();
            _equipmentPlanKey = current?.Character;
            try
            {
                _sections.SelectedValue = "plan";
                await RenderAsync();
            }
            finally { _equipmentPlanKey = null; }
        });

        Task DisplayAsync(int target)
        {
            Verify();
            mode = current == null ? 0 : target;
            var visible = mode switch { 1 => current!.EquipmentLines, 2 => current!.WishLines, _ => lines };
            primary.IsEnabled = mode != 0;
            gear.IsEnabled = current != null && mode != 1;
            wishes.IsEnabled = current != null && mode != 2;
            plan.IsEnabled = current != null;
            sort.IsEnabled = mode == 0;
            explanation.Visibility = mode == 1 || (mode == 0 && artifacts)
                ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            _status.Text = mode switch
            {
                2 when visible.Length == 0 => "没有匹配的祈愿记录。可导入同一 UID 的 UIGF 文件。",
                2 => "只列出档案中可匹配的祈愿记录，无法据此推断命座或首次获得时间。",
                1 => "按 GOOD 文件记录的穿戴位置关联。分次导入的角色、武器和圣遗物可能来自不同时间。",
                _ when visible.Length == 0 => file.Data.Good.ContainsKey(section) ? "该筛选条件下没有记录。" : "尚未导入该栏数据。",
                _ => ""
            };
            ShowRows(visible);
            return Task.CompletedTask;
        }

        async Task RefreshAsync()
        {
            Verify();
            if (picker.SelectedItem is not EquipmentChoice choice) return;
            bool ordered = sort.IsChecked == true;
            (lines, current) = await Task.Run(() =>
            {
                var key = choice.Key;
                var details = key == null ? null : index.Details(key);
                if (characters)
                {
                    var rows = index.Characters.Where(row => key == null || row.Key == key)
                        .Select(row => $"{row.Name}    {row.Detail}    {row.Key}").ToArray();
                    return (rows, details);
                }
                var filtered = equipment.AsEnumerable();
                if (key != null)
                {
                    var location = Engine.EquipmentIndex.Location(key);
                    filtered = filtered.Where(row => row.Owner == location);
                }
                if (choice.Equipped is bool equipped)
                    filtered = filtered.Where(row => (row.Owner != "") == equipped);
                if (ordered) filtered = filtered.OrderByDescending(row => row.CritValue);
                return (filtered.Select(row => row.Text).ToArray(), details);
            });
            Verify();
            summary.Text = current?.Summary ?? (characters
                ? "选择角色查看命座、天赋、穿戴套装与祈愿取得记录。"
                : "按装备状态或穿戴角色筛选。选择角色后可查看全部穿戴。");
            wishes.Content = current == null ? "祈愿取得" : $"祈愿取得（{current.WishLines.Length}）";
            await DisplayAsync(0);
        }

        var field = PlanningField(characters ? "角色" : "穿戴角色 / 装备状态", picker);
        if (artifacts) Add(field, sort, primary, gear, wishes, plan);
        else Add(field, primary, gear, wishes, plan);
        Add(summary);
        Add(explanation);
        primary.Click += async (_, _) => await Execute(() => DisplayAsync(0));
        gear.Click += async (_, _) => await Execute(() => DisplayAsync(1));
        wishes.Click += async (_, _) => await Execute(() => DisplayAsync(2));
        picker.SelectionChanged += async (_, _) => await Execute(RefreshAsync);
        sort.Click += async (_, _) => await Execute(RefreshAsync);
        await RefreshAsync();
    }
}
