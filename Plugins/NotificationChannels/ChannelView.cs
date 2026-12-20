using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
#if CHANNEL_BIND
using System.Windows.Media.Imaging;
using QRCoder;
#endif

namespace SoulLink.Plugins.Notifications;

internal sealed class ChannelView : ScrollViewer
{
    private readonly NotificationChannel module;
    private readonly StackPanel panel = new();
    private readonly Dictionary<string, Control> inputs = [];
    private readonly TextBlock result = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,12,0,4) };
    private readonly WrapPanel actions = new();
    private CancellationTokenSource? current;
#if CHANNEL_BIND
    private readonly Image qr = new() { Width = 172, Height = 172, Visibility = Visibility.Collapsed };
#endif

    internal ChannelView(NotificationChannel module)
    {
        this.module = module;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        SetResourceReference(FontFamilyProperty, "UiFont");
        SetResourceReference(ForegroundProperty, "TextPrimary");
        var card = ModuleSettingsColumns.CreateCard(panel);
        Content = new ModuleSettingsColumns(card, ChannelSetupGuide.Create())
        {
            Margin = new Thickness(0, 0, 12, 10),
            MaxWidth = 1120,
        };
        result.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AutomationProperties.SetLiveSetting(result, AutomationLiveSetting.Polite);
        var saved = module.Settings();
#if CHANNEL_BIND
        // WeChat supplies all of these values on scan. Keep the refreshed cursor and token out of editable UI.
        panel.Children.Add(qr);
        AddButton("扫码绑定微信", "bind", BindAsync);
#else
        var optional = new StackPanel();
        foreach (var field in ChannelProvider.Fields)
        {
            var value = saved.GetValueOrDefault(field.Key, field.Default);
            Control input = field.Secret ? new PasswordBox { Password = value } : new TextBox { Text = value };
            input.HorizontalContentAlignment = HorizontalAlignment.Left;
            var label = new Label
            {
                Content = new TextBlock { Text = field.Label, TextWrapping = TextWrapping.Wrap },
                Target = input, Padding = new Thickness(0, 8, 0, 4),
            };
            label.SetResourceReference(ForegroundProperty, "TextSecondary");
            AutomationProperties.SetLabeledBy(input, label);
            var form = field.Required || ShowWithRequiredFields(field.Key) ? panel : optional;
            form.Children.Add(label);
            form.Children.Add(input);
            inputs[field.Key] = input;
        }
        if (optional.Children.Count > 0)
        {
            var options = new Expander { Header = "可选设置", Content = optional, Margin = new Thickness(0, 10, 0, 0) };
            options.SetResourceReference(StyleProperty, "DesktopExpander");
            options.SetResourceReference(ForegroundProperty, "TextPrimary");
            panel.Children.Add(options);
        }
#if CHANNEL_EDITOR
        AddButton("选择 Discord 推送目标", "choose-target", EditAsync);
#endif
        if (inputs.Count > 0)
            AddButton("保存配置", "save", _ => { module.Save(ReadFields()); result.Text = "配置已保存。"; return Task.CompletedTask; });
#endif
        AddButton("发送测试通知", "test", async token =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var context = module.ContextForEditor(ReadFields());
            await ChannelProvider.SendAsync(context, "SoulLink 通知测试", "这是一条渠道配置测试通知。", timeout.Token);
            result.Text = "测试通知已提交。";
        });
        panel.Children.Add(actions);
        panel.Children.Add(result);
        result.Text = module.Status;
    }

    private static bool ShowWithRequiredFields(string key) => ChannelProvider.Id switch
    {
        "notify-discord-bot" => key is "channelIds" or "userIds",
        "notify-email" => key is "username" or "password",
        "notify-onebot" => key is "userId" or "groupId",
        "notify-webhook" => key == "sendTo",
        "notify-xxtui" => key == "channels",
        _ => false,
    };

    private Dictionary<string,string> ReadFields()
    {
        var fields = module.Settings();
        foreach (var (key, input) in inputs)
            fields[key] = input is PasswordBox password ? password.Password : ((TextBox)input).Text;
        return fields;
    }

    private void AddButton(string title, string action, Func<CancellationToken,Task> execute)
    {
        var button = new Button { Content = title, Margin = new Thickness(0,12,8,0), Padding = new Thickness(12,5,12,5) };
        button.SetResourceReference(StyleProperty, "GhostButton");
        actions.Children.Add(button);
        button.Click += async (_, _) =>
        {
            if (current != null) return;
            (CancellationTokenSource operation, TaskCompletionSource finished) work;
            try { work = module.BeginEditorOperation(); }
            catch (InvalidOperationException e) { module.Log.Write(action, "unavailable", e); result.Text = e.Message; return; }
            using var operation = work.operation;
            current = operation;
            result.Text = "";
            actions.IsEnabled = false;
            module.Log.Write(action, "started");
            try
            {
                await execute(operation.Token);
                module.Log.Write(action, action == "test" ? "submitted" : "completed");
            }
            catch (OperationCanceledException error) when (error.CancellationToken == operation.Token)
            {
                module.Log.Write(action, "cancelled", error);
            }
            catch (Exception error)
            {
                module.Log.Write(action, operation.IsCancellationRequested ? "cancelled" :
                    error is OperationCanceledException ? "timeout" : "failed", error);
                if (!operation.IsCancellationRequested) result.Text = NotificationChannel.ErrorText(error);
            }
            finally
            {
                current = null;
                actions.IsEnabled = true;
#if CHANNEL_BIND
                SetQr("");
#endif
                module.EndEditorOperation(work.finished);
            }
        };
    }

#if CHANNEL_EDITOR
    private async Task EditAsync(CancellationToken token)
    {
        var fields = ReadFields();
        var edited = await ChannelProvider.EditAsync(module.ContextForEditor(fields), Window.GetWindow(this), token);
        if (edited == null) throw new OperationCanceledException(token);
        token.ThrowIfCancellationRequested();
        foreach (var (key,value) in edited)
        {
            if (inputs.TryGetValue(key,out var input) && input is TextBox text) text.Text = value;
        }
        result.Text = "目标已选定，点击「保存配置」生效。";
    }
#endif

#if CHANNEL_BIND
    private async Task BindAsync(CancellationToken token)
    {
        var values = await ChannelProvider.BindAsync(module.ContextForEditor(ReadFields()),
            message => Dispatcher.InvokeAsync(() => { if (!token.IsCancellationRequested) result.Text = message; }),
            url => Dispatcher.InvokeAsync(() => { if (!token.IsCancellationRequested) SetQr(url); }), token);
        token.ThrowIfCancellationRequested();
        module.Save(new(values));
        result.Text = "已绑定微信。";
    }

    private void SetQr(string value)
    {
        if (value.Length == 0) { qr.Source = null; qr.Visibility = Visibility.Collapsed; return; }
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(value, QRCodeGenerator.ECCLevel.M);
        using var code = new PngByteQRCode(data);
        using var stream = new MemoryStream(code.GetGraphic(5));
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        qr.Source = bitmap;
        qr.Visibility = Visibility.Visible;
    }
#endif

    internal void SetActive(bool active)
    {
        if (!active) current?.Cancel();
        else if (current == null) result.Text = module.Status;
    }
}
