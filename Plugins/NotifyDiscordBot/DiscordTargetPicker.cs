using System.Collections.ObjectModel;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SoulLink.Plugins.Notifications;

internal static partial class ChannelProvider
{
    public static Task<IReadOnlyDictionary<string, string>?> EditAsync(ChannelContext c, Window? owner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var token = ReadToken(c);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var picker = new TargetPicker(c, token, lifetime.Token)
        {
            Owner = owner,
            WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
        };
        picker.Closed += (_, _) => lifetime.Cancel();
        using var cancel = ct.Register(() => picker.Dispatcher.InvokeAsync(() =>
        {
            if (picker.IsVisible)
                picker.Close();
        }));
        return Task.FromResult(picker.ShowDialog() == true ? picker.Result : null);
    }

    private static async Task<JsonElement> FetchAsync(ChannelContext c, string token, string path, string operation,
        CancellationToken ct)
    {
        using var request = CreateRequest(HttpMethod.Get, path, token);
        using var response = await c.Http.SendAsync(request, ct).ConfigureAwait(false);
        if (operation == "读取成员" && (int)response.StatusCode == 403)
        {
            throw new InvalidOperationException(
                "Discord 未允许读取成员。可在机器人后台开启 Server Members Intent，或手动填写用户 ID。");
        }
        EnsureDiscordSuccess(response, operation);
        var result = await ChannelContext.ReadJsonAsync(response, ct).ConfigureAwait(false);
        return result.ValueKind == JsonValueKind.Array
            ? result
            : throw new InvalidOperationException("Discord 返回了无效的列表。");
    }

    private static async Task<DiscordChoice[]> ReadGuildsAsync(ChannelContext c, string token, CancellationToken ct)
    {
        var result = await FetchAsync(c, token, "/users/@me/guilds", "读取服务器", ct).ConfigureAwait(false);
        return result.EnumerateArray()
            .Select(item => new DiscordChoice(GetString(item, "id"), GetString(item, "name"), false))
            .Where(item => IsSnowflake(item.Id))
            .OrderBy(item => item.Label, StringComparer.CurrentCulture)
            .ToArray();
    }

    private static async Task<DiscordChoice[]> ReadChannelsAsync(ChannelContext c, string token, string guildId,
        CancellationToken ct)
    {
        var result = await FetchAsync(c, token, $"/guilds/{guildId}/channels", "读取频道", ct).ConfigureAwait(false);
        var channels = result.EnumerateArray().Select(item => new
        {
            Id = GetString(item, "id"),
            Name = GetString(item, "name"),
            Parent = GetString(item, "parent_id"),
            Type = GetInt(item, "type"),
            Position = GetInt(item, "position"),
        }).Where(item => IsSnowflake(item.Id)).ToArray();
        var categories = channels.Where(item => item.Type == 4)
            .ToDictionary(item => item.Id, StringComparer.Ordinal);
        return channels.Where(item => item.Type is 0 or 5)
            .OrderBy(item => categories.GetValueOrDefault(item.Parent)?.Position ?? -1)
            .ThenBy(item => item.Position)
            .ThenBy(item => item.Name, StringComparer.CurrentCulture)
            .Select(item => new DiscordChoice(item.Id,
                categories.TryGetValue(item.Parent, out var category) ? $"{category.Name} / #{item.Name}" : $"#{item.Name}", false))
            .ToArray();
    }

    private static async Task<DiscordChoice[]> ReadMembersAsync(ChannelContext c, string token, string guildId,
        CancellationToken ct)
    {
        var members = new Dictionary<string, DiscordChoice>(StringComparer.Ordinal);
        var after = "";
        for (var page = 0; page < 10; page++)
        {
            var pageSuffix = after.Length == 0 ? "" : $"&after={after}";
            var result = await FetchAsync(c, token, $"/guilds/{guildId}/members?limit=1000{pageSuffix}", "读取成员",
                ct).ConfigureAwait(false);
            var last = after;
            foreach (var member in result.EnumerateArray())
            {
                if (member.ValueKind != JsonValueKind.Object || !member.TryGetProperty("user", out var user))
                    continue;
                var id = GetString(user, "id");
                if (!IsSnowflake(id))
                    continue;
                last = id;
                var label = new[] { GetString(member, "nick"), GetString(user, "global_name"), GetString(user, "username"), id }
                    .First(value => value.Length != 0);
                members[id] = new DiscordChoice(id, "@" + label, true);
            }
            if (result.GetArrayLength() < 1000 || last == after)
                break;
            after = last;
        }
        return members.Values.OrderBy(item => item.Label, StringComparer.CurrentCulture).ToArray();
    }

    private static string GetString(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static int GetInt(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : -1;

    private sealed record DiscordChoice(string Id, string Label, bool IsDirect);

    private sealed class TargetPicker : Window
    {
        private readonly ChannelContext _context;
        private readonly string _token;
        private readonly CancellationToken _lifetime;
        private readonly ComboBox _guilds = new() { DisplayMemberPath = nameof(DiscordChoice.Label), MinWidth = 220 };
        private readonly ComboBox _types = new() { ItemsSource = new[] { "频道", "成员（私信）" }, SelectedIndex = 0, MinWidth = 130 };
        private readonly ListBox _choices = new() { DisplayMemberPath = nameof(DiscordChoice.Label), SelectionMode = SelectionMode.Extended };
        private readonly ListBox _selected = new() { DisplayMemberPath = nameof(DiscordChoice.Label), SelectionMode = SelectionMode.Extended };
        private readonly ObservableCollection<DiscordChoice> _draft;
        private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
        private CancellationTokenSource? _choiceLoad;
        private bool _started;

        public TargetPicker(ChannelContext context, string token, CancellationToken lifetime)
        {
            _context = context;
            _token = token;
            _lifetime = lifetime;
            _draft = new ObservableCollection<DiscordChoice>(
                ExistingTargets(context.Get("channelIds"), false).Concat(ExistingTargets(context.Get("userIds"), true)));
            _selected.ItemsSource = _draft;

            Title = "选择 Discord 推送目标";
            Width = 680;
            Height = 525;
            MinWidth = 530;
            MinHeight = 405;
            ShowInTaskbar = false;
            SetResourceReference(BackgroundProperty, "DesktopChrome");
            SetResourceReference(ForegroundProperty, "TextPrimary");
            AutomationProperties.SetName(_guilds, "服务器");
            AutomationProperties.SetName(_types, "目标类型");
            AutomationProperties.SetName(_choices, "可选目标");
            AutomationProperties.SetName(_selected, "已选目标");
            AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
            ApplyListColors(_choices);
            ApplyListColors(_selected);
            _status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");

            var guildLabel = Label("服务器", _guilds);
            var typeLabel = Label("目标类型", _types);
            var settings = new WrapPanel();
            settings.Children.Add(guildLabel);
            settings.Children.Add(_guilds);
            settings.Children.Add(typeLabel);
            settings.Children.Add(_types);
            var columns = new Grid { Margin = new Thickness(0, 10, 0, 8) };
            columns.ColumnDefinitions.Add(new ColumnDefinition());
            columns.ColumnDefinitions.Add(new ColumnDefinition());
            columns.Children.Add(BuildList("可选目标", _choices, "加入选中目标", AddSelected));
            var selection = BuildList("已选目标", _selected, "移除选中目标", RemoveSelected);
            selection.Margin = new Thickness(10, 0, 0, 0);
            Grid.SetColumn(selection, 1);
            columns.Children.Add(selection);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var cancel = Button("取消", () => DialogResult = false);
            cancel.IsCancel = true;
            var save = Button("确定", Save);
            save.SetResourceReference(StyleProperty, "PrimaryButton");
            buttons.Children.Add(cancel);
            buttons.Children.Add(save);
            var footer = new StackPanel();
            footer.Children.Add(_status);
            footer.Children.Add(buttons);
            var layout = new DockPanel { Margin = new Thickness(16) };
            DockPanel.SetDock(settings, Dock.Top);
            DockPanel.SetDock(footer, Dock.Bottom);
            layout.Children.Add(settings);
            layout.Children.Add(footer);
            layout.Children.Add(columns);
            Content = layout;

            Loaded += async (_, _) => await LoadGuildsAsync();
            _guilds.SelectionChanged += async (_, _) => await LoadChoicesAsync();
            _types.SelectionChanged += async (_, _) => await LoadChoicesAsync();
        }

        public IReadOnlyDictionary<string, string>? Result { get; private set; }

        private static IEnumerable<DiscordChoice> ExistingTargets(string value, bool direct) =>
            value.Split(IdSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(IsSnowflake).Distinct(StringComparer.Ordinal)
                .Select(id => new DiscordChoice(id, (direct ? "私信 " : "频道 ") + id, direct));

        private async Task LoadGuildsAsync()
        {
            if (_started)
                return;
            _started = true;
            _status.Text = "正在读取 Discord 服务器…";
            try
            {
                var guilds = await ReadGuildsAsync(_context, _token, _lifetime);
                _lifetime.ThrowIfCancellationRequested();
                _guilds.ItemsSource = guilds;
                if (guilds.Length == 0)
                    _status.Text = "机器人尚未加入服务器。可邀请机器人加入服务器后重试，或手动填写 ID。";
                else
                    _guilds.SelectedIndex = 0;
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _status.Text = Failure(ex);
            }
        }

        private async Task LoadChoicesAsync()
        {
            _choiceLoad?.Cancel();
            _choices.ItemsSource = null;
            if (_guilds.SelectedItem is not DiscordChoice guild || _lifetime.IsCancellationRequested)
                return;
            using var load = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
            _choiceLoad = load;
            var direct = _types.SelectedIndex == 1;
            _status.Text = direct ? "正在读取 Discord 成员…" : "正在读取 Discord 频道…";
            try
            {
                var choices = direct
                    ? await ReadMembersAsync(_context, _token, guild.Id, load.Token)
                    : await ReadChannelsAsync(_context, _token, guild.Id, load.Token);
                load.Token.ThrowIfCancellationRequested();
                _choices.ItemsSource = choices;
                var byId = choices.ToDictionary(item => item.Id, StringComparer.Ordinal);
                for (var i = 0; i < _draft.Count; i++)
                {
                    if (_draft[i].IsDirect == direct && byId.TryGetValue(_draft[i].Id, out var choice))
                        _draft[i] = choice;
                }
                _status.Text = choices.Length == 0 ? "此服务器没有可选目标。" : "";
            }
            catch (OperationCanceledException) when (load.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (!load.IsCancellationRequested)
                    _status.Text = Failure(ex);
            }
            finally
            {
                if (_choiceLoad == load)
                    _choiceLoad = null;
            }
        }

        private void AddSelected()
        {
            foreach (var choice in _choices.SelectedItems.OfType<DiscordChoice>())
            {
                if (!_draft.Any(item => item.Id == choice.Id && item.IsDirect == choice.IsDirect))
                    _draft.Add(choice);
            }
        }

        private void RemoveSelected()
        {
            foreach (var choice in _selected.SelectedItems.OfType<DiscordChoice>().ToArray())
                _draft.Remove(choice);
        }

        private void Save()
        {
            Result = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["channelIds"] = string.Join(", ", _draft.Where(item => !item.IsDirect).Select(item => item.Id)),
                ["userIds"] = string.Join(", ", _draft.Where(item => item.IsDirect).Select(item => item.Id)),
            };
            DialogResult = true;
        }

        private static string Failure(Exception ex) => ex is InvalidOperationException
            ? ex.Message : "无法读取 Discord，检查网络连接后可重试或手动填写 ID。";

        private static void ApplyListColors(ListBox list)
        {
            list.SetResourceReference(BackgroundProperty, "DesktopPanel");
            list.SetResourceReference(ForegroundProperty, "TextPrimary");
            list.SetResourceReference(BorderBrushProperty, "StrokeSoft");
            list.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "NavItem");
        }

        private static DockPanel BuildList(string title, ListBox list, string action, Action click)
        {
            var panel = new DockPanel();
            var label = Label(title, list);
            var button = Button(action, click);
            DockPanel.SetDock(label, Dock.Top);
            DockPanel.SetDock(button, Dock.Bottom);
            panel.Children.Add(label);
            panel.Children.Add(button);
            panel.Children.Add(list);
            return panel;
        }

        private static Label Label(string title, Control target)
        {
            var label = new Label { Content = title, Target = target, VerticalAlignment = VerticalAlignment.Center };
            label.SetResourceReference(ForegroundProperty, "TextPrimary");
            return label;
        }

        private static Button Button(string title, Action click)
        {
            var button = new Button { Content = title, Margin = new Thickness(6, 6, 0, 0) };
            button.SetResourceReference(StyleProperty, "GhostButton");
            button.Click += (_, _) => click();
            return button;
        }
    }
}
