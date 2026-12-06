using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;

namespace SoulLink.Controls;

public sealed class ConsoleToolbarCodecText : Decorator
{
    private const string Separator = " · ";
    private string[] _labels = [];
    private string _details = "";

    internal bool FitsAvailableWidth { get; private set; }

    internal void SetCodecs(string? observed, string waiting)
    {
        if (Child is not TextBlock text) return;
        var details = string.IsNullOrWhiteSpace(observed) ? waiting : "收到的图形编码 · " + observed;
        if (_details == details) return;
        _details = details;
        _labels = string.IsNullOrWhiteSpace(observed) ? [waiting]
            : observed.Split(Separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(name => name is "RemoteFX Progressive" or "RemoteFX Progressive v2" ? "RemoteFX" : name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        if (_labels.Length == 0) _labels = [waiting];
        text.ToolTip = details;
        AutomationProperties.SetName(text, details);
        UIElementAutomationPeer.FromElement(text)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is not TextBlock text || _labels.Length == 0)
        {
            FitsAvailableWidth = true;
            return base.MeasureOverride(constraint);
        }

        var typeface = new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch);
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        string candidate = _labels[0];
        FitsAvailableWidth = false;
        for (int count = _labels.Length; count > 0; count--)
        {
            candidate = FormatLabels(count);
            double width = new FormattedText(candidate, CultureInfo.CurrentUICulture, text.FlowDirection,
                typeface, text.FontSize, Brushes.Black, pixelsPerDip).Width;
            if (width > constraint.Width) continue;
            FitsAvailableWidth = true;
            break;
        }

        if (text.Text != candidate) text.Text = candidate;
        return base.MeasureOverride(constraint);
    }

    private string FormatLabels(int count)
    {
        string remaining = count == _labels.Length ? "" : " +" + (_labels.Length - count);
        if (count == 1) return _labels[0] + remaining;
        int firstLine = count / 2;
        return string.Join(Separator, _labels, 0, firstLine) + "\n"
            + string.Join(Separator, _labels, firstLine, count - firstLine) + remaining;
    }
}
