using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

/// <summary>Keep an asynchronous result on its originating page until the user opens it.</summary>
public sealed class ManualFlowResultButton : Button
{
    private string _detail = "";
    private bool _error;

    public ManualFlowResultButton()
    {
        Visibility = Visibility.Collapsed;
        HorizontalAlignment = HorizontalAlignment.Left;
        HorizontalContentAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetLiveSetting(this, AutomationLiveSetting.Polite);
    }

    internal void Report(AutomationFlow flow, FlowRunner.RunResult result)
    {
        string steps = string.Join(Environment.NewLine, result.Steps);
        string detail = steps.Length == 0 ? result.Message : result.Message + Environment.NewLine + Environment.NewLine + steps;
        Present(flow, result.Message, detail, false);
    }

    internal void ReportError(AutomationFlow flow, Exception error)
    {
        if (error is OperationCanceledException)
            Present(flow, "运行已取消", "已取消本次手动运行。", false);
        else
            Present(flow, "运行失败", error.Message, true);
    }

    private void Present(AutomationFlow flow, string summary, string detail, bool error)
    {
        _detail = detail;
        _error = error;
        var owner = Window.GetWindow(this);
        // Even an active SoulLink window may now be showing a different RDP tab.
        if (owner is { IsActive: true } && Parent is FrameworkElement { IsVisible: true } &&
            !flow.Nodes.Any(n => n.Type == FlowNodeType.ActStartOneDragon &&
                FlowNodeCatalog.ReadLaunchMode(n) == FlowNodeCatalog.LaunchModeChildProcess))
        {
            Visibility = Visibility.Collapsed;
            ShowDetail(owner);
            return;
        }

        string label = $"查看结果 · {flow.DisplayName} · {summary}";
        Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip = label;
        AutomationProperties.SetName(this, label);
        Visibility = Visibility.Visible;
    }

    protected override void OnClick()
    {
        base.OnClick();
        ShowDetail(Window.GetWindow(this));
    }

    private void ShowDetail(Window? owner)
    {
        if (_error) ThemedMessage.Error(owner, "运行失败", _detail);
        else ThemedMessage.Info(owner, "执行结果", _detail);
    }
}
