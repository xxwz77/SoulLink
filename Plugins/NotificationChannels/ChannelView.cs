using System.Windows;
using System.Windows.Controls;
#if CHANNEL_BIND
using System.Windows.Media.Imaging;
using QRCoder;
#endif

namespace SoulLink.Plugins.Notifications;

internal sealed class ChannelView : ScrollViewer
{
    private readonly NotificationChannel module;
    private readonly StackPanel panel = new() { Margin = new Thickness(16), MaxWidth = 680,
        HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Dictionary<string, Control> inputs = [];
    private readonly TextBlock result = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,12,0,4) };
    private readonly StackPanel actions = new() { Orientation = Orientation.Horizontal };
    private CancellationTokenSource? current;
#if CHANNEL_BIND
    private readonly Image qr = new() { Width = 172, Height = 172, Visibility = Visibility.Collapsed };
#endif

    internal ChannelView(NotificationChannel module)
    {
        this.module = module;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        Content = panel;
        panel.Children.Add(new TextBlock { Text = ChannelProvider.Name, FontSize = 22,
            FontWeight = FontWeights.SemiBold, Margin = new Thickness(0,0,0,8) });
        panel.Children.Add(new TextBlock { Text = "在「消息订阅」勾选事件后，此渠道会推送匹配的通知。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,12) });
        var saved = module.Settings();
#if CHANNEL_BIND
        // WeChat supplies all of these values on scan. Keep the refreshed cursor and token out of editable UI.
        panel.Children.Add(qr);
        AddButton("扫码绑定微信", BindAsync);
#else
        foreach (var field in ChannelProvider.Fields)
        {
            var value = saved.GetValueOrDefault(field.Key, field.Default);
            Control input = field.Secret ? new PasswordBox { Password = value } : new TextBox { Text = value };
            input.MinWidth = 260;
            input.HorizontalContentAlignment = HorizontalAlignment.Left;
            panel.Children.Add(new Label { Content = field.Label, Target = input, Padding = new Thickness(0,6,0,3) });
            panel.Children.Add(input);
            inputs[field.Key] = input;
        }
#if CHANNEL_EDITOR
        AddButton("选择 Discord 推送目标", EditAsync);
#endif
        if (inputs.Count > 0)
            AddButton("保存配置", _ => { module.Save(ReadFields()); result.Text = "配置已保存。"; return Task.CompletedTask; });
#endif
        AddButton("发送测试通知", async token =>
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

    private Dictionary<string,string> ReadFields()
    {
        var fields = module.Settings();
        foreach (var (key, input) in inputs)
            fields[key] = input is PasswordBox password ? password.Password : ((TextBox)input).Text;
        return fields;
    }

    private void AddButton(string title, Func<CancellationToken,Task> execute)
    {
        var button = new Button { Content = title, Margin = new Thickness(0,12,8,0), Padding = new Thickness(12,5,12,5) };
        actions.Children.Add(button);
        button.Click += async (_, _) =>
        {
            if (current != null) return;
            (CancellationTokenSource operation, TaskCompletionSource finished) work;
            try { work = module.BeginEditorOperation(); }
            catch (InvalidOperationException e) { result.Text = e.Message; return; }
            using var operation = work.operation;
            current = operation;
            result.Text = "";
            actions.IsEnabled = false;
            try { await execute(operation.Token); }
            catch (Exception error) { if (!operation.IsCancellationRequested) result.Text = NotificationChannel.ErrorText(error); }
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
        if (edited == null) return;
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
