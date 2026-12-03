using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SoulLink.Plugins;

internal sealed class ModuleSettingsColumns : Panel
{
    private const double SplitWidth = 730;
    private const double Gap = 14;
    private readonly FrameworkElement _settings;
    private readonly FrameworkElement _guide;

    internal ModuleSettingsColumns(FrameworkElement settings, FrameworkElement guide)
    {
        _settings = settings;
        _guide = guide;
        Children.Add(settings);
        Children.Add(guide);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double guideWidth = GetGuideWidth(availableSize.Width);
        bool split = guideWidth > 0;
        _settings.Measure(new Size(split ? availableSize.Width - guideWidth - Gap : availableSize.Width, availableSize.Height));
        _guide.Measure(new Size(split ? guideWidth : availableSize.Width, availableSize.Height));
        Size settings = _settings.DesiredSize;
        Size guide = _guide.DesiredSize;
        return split
            ? new Size(settings.Width + Gap + guide.Width, Math.Max(settings.Height, guide.Height))
            : new Size(Math.Max(settings.Width, guide.Width), settings.Height + Gap + guide.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double guideWidth = GetGuideWidth(finalSize.Width);
        if (guideWidth > 0)
        {
            double leftWidth = finalSize.Width - guideWidth - Gap;
            _settings.Arrange(new Rect(0, 0, leftWidth, _settings.DesiredSize.Height));
            _guide.Arrange(new Rect(leftWidth + Gap, 0, guideWidth, _guide.DesiredSize.Height));
        }
        else
        {
            double guideTop = _settings.DesiredSize.Height + Gap;
            _settings.Arrange(new Rect(0, 0, finalSize.Width, _settings.DesiredSize.Height));
            _guide.Arrange(new Rect(0, guideTop, finalSize.Width, _guide.DesiredSize.Height));
        }
        return finalSize;
    }

    private static double GetGuideWidth(double width) =>
        double.IsFinite(width) && width >= SplitWidth ? Math.Min(360, width * 0.36) : 0;

    internal static Border CreateCard(FrameworkElement content)
    {
        var card = new Border { Child = content };
        card.SetResourceReference(FrameworkElement.StyleProperty, "DesktopCard");
        const string background = "ModuleSettingsSurface";
        // Older desktop hosts only provide the shared form surface.
        card.SetResourceReference(Border.BackgroundProperty,
            Application.Current?.TryFindResource(background) == null ? "FieldBackground" : background);
        return card;
    }

    internal static Border CreateGuide(string title, params (string Heading, string Body)[] steps)
    {
        var panel = new StackPanel();
        var heading = Text(title, "TextPrimary", 16, FontWeights.SemiBold);
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        panel.Children.Add(heading);
        foreach (var step in steps)
        {
            var label = Text(step.Heading, "TextPrimary", 13, FontWeights.SemiBold);
            label.Margin = new Thickness(0, 10, 0, 3);
            panel.Children.Add(label);
            panel.Children.Add(Text(step.Body, "TextSecondary", 13, FontWeights.Normal));
        }
        return CreateCard(panel);
    }

    private static TextBlock Text(string text, string foreground, double size, FontWeight weight)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size, FontWeight = weight };
        block.SetResourceReference(TextBlock.ForegroundProperty, foreground);
        return block;
    }
}
