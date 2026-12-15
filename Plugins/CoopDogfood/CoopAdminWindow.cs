using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shell;
using SoulLink.Controls;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopDogfood;

internal abstract class CoopAdminWindow : Window
{
    private readonly CancellationTokenSource _lifetime;
    private readonly Func<bool> _authorized;
    private readonly ContentControl _body = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch,
        Focusable = false
    };
    protected readonly CoopRoomSettingsApi Api;
    protected readonly object Session;
    protected readonly CancellationToken Token;
    protected readonly TextBlock Status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    protected bool IsBusy { get; private set; }
    internal Task Pending { get; private set; } = Task.CompletedTask;
    internal bool IsWriting { get; private set; }

    protected CoopAdminWindow(CoopRoomSettingsApi api, object session, Func<bool> authorized, CancellationToken viewToken,
        string title, double width, double height)
    {
        (Api, Session, _authorized) = (api, session, authorized);
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(viewToken);
        Token = _lifetime.Token;
        Title = title;
        Width = Math.Clamp(SystemParameters.WorkArea.Width - 24, 1, width);
        Height = Math.Clamp(SystemParameters.WorkArea.Height - 36, 1, height);
        MinWidth = Math.Min(640, Width);
        MinHeight = Math.Min(405, Height);
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        UseLayoutRounding = true;
        SetResourceReference(FontFamilyProperty, "UiFont");
        SetResourceReference(BackgroundProperty, "DialogSurface");
        SetResourceReference(ForegroundProperty, "TextPrimary");
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 48, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(12), UseAeroCaptionButtons = false
        });

        var heading = new TextBlock
        {
            Text = title, FontWeight = FontWeights.SemiBold, FontSize = 18,
            Margin = new Thickness(20, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        var close = new Button { Content = "×", Margin = new Thickness(4, 0, 12, 0) };
        close.SetResourceReference(StyleProperty, "WindowButton");
        close.Click += (_, _) => Close();
        AutomationProperties.SetName(close, "关闭");
        WindowChrome.SetIsHitTestVisibleInChrome(close, true);
        DockPanel.SetDock(close, Dock.Right);
        var header = new DockPanel { Height = 48, Children = { close, heading } };
        DockPanel.SetDock(header, Dock.Top);
        var layout = new DockPanel { Children = { header, _body } };
        _body.Margin = new Thickness(18, 4, 18, 18);
        var surface = new Grid { ClipToBounds = true, Children = { new AuroraBackdrop { Opacity = 0.48 }, layout } };
        var border = new Border { Child = surface, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12) };
        border.SetResourceReference(Border.BorderBrushProperty, "DesktopGlassEdge");
        Content = border;
        Status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        AutomationProperties.SetLiveSetting(Status, AutomationLiveSetting.Polite);
        InputBindings.Add(new KeyBinding(SystemCommands.CloseWindowCommand, Key.Escape, ModifierKeys.None));
        CommandBindings.Add(new CommandBinding(SystemCommands.CloseWindowCommand, (_, _) => Close()));
    }

    protected void SetBody(FrameworkElement content) => _body.Content = content;
    protected bool Current() => !Token.IsCancellationRequested && _authorized() &&
        ReferenceEquals(RemoteLink.CoopOwnerSession, Session);

    protected void Run(Func<Task> action, string pendingMessage, bool writing = false)
    {
        if (IsBusy || !Current()) return;
        IsBusy = true;
        IsWriting = writing;
        Status.Text = pendingMessage;
        UpdateControls();
        Pending = CompleteAsync(action);
    }

    protected abstract void UpdateControls();
    protected virtual string ConflictMessage => "状态已改变，请刷新后再试。";

    private async Task CompleteAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) when (Token.IsCancellationRequested) { }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            if (Current()) Status.Text = "当前账号没有执行此操作的管理员权限。";
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Conflict)
        {
            if (Current()) Status.Text = ConflictMessage;
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            if (Current()) Status.Text = "联机后台尚未提供此功能，或目标已不存在。";
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException)
        {
            if (Current()) Status.Text = "未能核对联机管理结果，请刷新后再试。";
        }
        finally
        {
            IsBusy = IsWriting = false;
            if (Current()) UpdateControls();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _lifetime.Cancel();
        _ = Pending.ContinueWith((_, state) => ((CancellationTokenSource)state!).Dispose(), _lifetime,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        base.OnClosed(e);
    }

    protected static Border Card(FrameworkElement child)
    {
        var card = new Border { Child = child, Padding = new Thickness(14) };
        card.SetResourceReference(StyleProperty, "GlassCardStrong");
        return card;
    }

    protected static Button Button(string text, string style = "GhostButton")
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 8, 6) };
        button.SetResourceReference(StyleProperty, style);
        return button;
    }

    protected static FrameworkElement Field(string text, Control control)
    {
        var caption = new Label { Content = text, Target = control, Padding = new Thickness(0, 0, 0, 4) };
        caption.SetResourceReference(ForegroundProperty, "TextPrimary");
        AutomationProperties.SetLabeledBy(control, caption);
        return new StackPanel { Margin = new Thickness(0, 0, 0, 10), Children = { caption, control } };
    }
}
