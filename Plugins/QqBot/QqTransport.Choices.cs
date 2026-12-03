using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace SoulLink.Plugins.QqBot;

internal sealed partial class QqTransport
{
    private const int MarkdownPermissionDenied = 40034090;
    private long _nextChoiceKeyboardAttempt;
    private long _nextGroupKeyboardAttempt;

    internal sealed record ChoiceButton(string Label, string Command, bool SendCommand = false);

    private bool CanReceiveInteractions
    {
        get { lock (_lifecycle) return _active?.InteractionReady == true; }
    }

    private static Inbound? ReadPrivateInteraction(JsonElement data)
    {
        var payload = Member(data, "data");
        if ((Int(data, "type") ?? Int(payload, "type")) != 11 || String(data, "group_openid") != null ||
            String(data, "scene") is { } scene && scene != "c2c" || Int(data, "chat_type") is { } chat && chat != 2 ||
            String(data, "scene") == null && Int(data, "chat_type") != 2) return null;
        var resolved = Member(payload, "resolved");
        string? openId = String(data, "user_openid") ?? String(resolved, "user_id");
        string? id = String(data, "id");
        string? command = String(resolved, "button_data");
        if (!ValidOpenId(openId) || !VisibleAscii(id, 128) || command is not { Length: > 0 and <= 80 } ||
            !(command.StartsWith("会话按钮 ", StringComparison.Ordinal) || command.StartsWith("会话翻页 ", StringComparison.Ordinal) ||
                command.StartsWith("确认注销 ", StringComparison.Ordinal) || command.StartsWith("确认重启 ", StringComparison.Ordinal) ||
                command.StartsWith("动作截图按钮 ", StringComparison.Ordinal) || command.StartsWith("快捷动作按钮 ", StringComparison.Ordinal) ||
                command.StartsWith("快捷动作翻页 ", StringComparison.Ordinal))) return null;
        return new(openId!, command, id!, "", null, Interaction: true);
    }

    private async Task AcknowledgeInteractionAsync(string eventId, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var token = await AccessTokenAsync(timeout.Token).ConfigureAwait(false);
            using var response = await RequestAsync(HttpMethod.Put, "interactions/" + Uri.EscapeDataString(eventId),
                new { code = 0 }, token, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or OperationCanceledException)
        {
            Report("QQ 私聊按键未确认 · " + LookupFailure(error));
        }
    }

    internal Task SendPrivateChoicesAsync(string openId, string text, string msgId, ChoiceButton[][] rows,
        CancellationToken ct, Func<bool> authorized, int msgSeq = 1, string? fallbackText = null, bool interaction = false)
        => SendChoicesAsync(new(QqDestinationKind.Personal, openId), text, msgId, rows, ct, authorized, msgSeq, fallbackText, interaction);

    internal Task SendGroupChoicesAsync(QqDestination group, string text, string msgId, ChoiceButton[][] rows,
        CancellationToken ct, Func<bool> authorized, string fallbackText)
        => SendChoicesAsync(group, text, msgId, rows, ct, authorized, 1, fallbackText, false);

    internal async Task SendChoicesAsync(QqDestination recipient, string text, string msgId, ChoiceButton[][] rows,
        CancellationToken ct, Func<bool> authorized, int msgSeq, string? fallbackText, bool interaction)
    {
        bool group = recipient.Kind == QqDestinationKind.Group;
        ref long nextChoiceAttempt = ref (group ? ref _nextGroupKeyboardAttempt : ref _nextChoiceKeyboardAttempt);
        if (string.IsNullOrWhiteSpace(msgId) || rows.Length is < 1 or > 5
            || rows.Any(row => row.Length is < 1 or > 5))
            throw new ArgumentException("QQ 按钮需要原消息及有效的按钮行。");
        if ((CanReceiveInteractions || rows.All(row => row.All(button => button.SendCommand)))
            && Volatile.Read(ref nextChoiceAttempt) <= _now().UtcTicks)
        {
            using var lifetime = LinkLifetime(ct);
            var fields = MessageFields(2, msgId, msgSeq, interaction);
            fields["markdown"] = new { content = MarkdownText(text) };
            fields["keyboard"] = new
            {
                content = new
                {
                    rows = rows.Select((row, line) => new
                    {
                        buttons = row.Select((button, column) => new
                        {
                            id = (line * 5 + column + 1).ToString(CultureInfo.InvariantCulture),
                            render_data = new { label = button.Label, visited_label = button.Label, style = 1 },
                            action = ButtonAction(button)
                        }).ToArray()
                    }).ToArray()
                }
            };
            try
            {
                await SendMessageAsync(RecipientPath(recipient), fields, lifetime.Token, authorized).ConfigureAwait(false);
                return;
            }
            catch (ApiException error) when (error.Code == MarkdownPermissionDenied
                || error.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden)
            {
                // The platform explicitly rejected the rich reply. Retrying the same message sequence as text is safe.
                if (error.Code == MarkdownPermissionDenied)
                    Interlocked.Exchange(ref (group ? ref _nextGroupKeyboardAttempt : ref _nextChoiceKeyboardAttempt), _now().AddHours(1).UtcTicks);
            }
        }
        await SendTextAsync(recipient, fallbackText ?? text, msgId, ct, authorized, msgSeq, interaction).ConfigureAwait(false);
    }

    private static Dictionary<string, object> ButtonAction(ChoiceButton button)
    {
        var action = new Dictionary<string, object>
        {
            ["type"] = button.SendCommand ? 2 : 1,
            ["data"] = button.Command,
            ["permission"] = new { type = 2 },
            ["unsupport_tips"] = button.Command.StartsWith("确认重启 ", StringComparison.Ordinal) ? "请发送“确认重启”。" :
                button.Command.StartsWith("确认注销 ", StringComparison.Ordinal) ? "请发送“确认注销”。" :
                button.Command.StartsWith("动作截图按钮 ", StringComparison.Ordinal) ? "请发送“5秒后截图”或“10秒后截图”。" :
                button.Command.StartsWith("快捷动作", StringComparison.Ordinal) ? "请发送“动作列表 文字”获取文字选单。" :
                button.Command.StartsWith("群会话", StringComparison.Ordinal) ? "请 @机器人 发送“选会话 文字”。" :
                button.Command.StartsWith("群动作", StringComparison.Ordinal) ? "请 @机器人 发送“快捷动作”。" :
                "请发「会话列表」并回复编号。"
        };
        if (button.SendCommand) action["enter"] = true;
        return action;
    }

    private static string MarkdownText(string text)
    {
        // Treat names and local labels as text, so punctuation cannot turn them into links or mentions.
        return new string(text.Select(ch => ch switch
        {
            '#' => '＃', '*' => '＊', '_' => '＿', '[' => '［', ']' => '］', '<' => '＜', '>' => '＞',
            '(' => '（', ')' => '）', '+' => '＋', '-' => '－', '!' => '！', '~' => '～', '`' => '｀',
            '\\' => '＼', '|' => '｜', '@' => '＠', '.' => '．', ':' => '：', _ => ch
        }).ToArray()).Replace("\n", "\n\n", StringComparison.Ordinal);
    }
}
