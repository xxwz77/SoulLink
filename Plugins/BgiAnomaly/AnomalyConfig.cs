using System;
using System.Collections.Generic;

namespace SoulLink.Plugins.BgiAnomaly;

internal sealed record AnomalyConfig
{
    public bool Enabled { get; init; }
    public int IntervalSeconds { get; init; } = 5;
    public IReadOnlyList<AnomalyRule> Rules { get; init; } = [];
}

internal sealed record AnomalyRule
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public string TemplateFile { get; init; } = "";
    public double Threshold { get; init; } = 0.95;
    public int CooldownSeconds { get; init; } = 30;
    public string AccountId { get; init; } = "";
    public string TargetBinding { get; init; } = "";
    public IReadOnlyList<AnomalyAction> Actions { get; init; } = [];
}

internal sealed record AnomalyAction
{
    public AnomalyActionKind Kind { get; init; }
    public string Key { get; init; } = "";
    public int OffsetX { get; init; }
    public int OffsetY { get; init; }
    public int DelayMs { get; init; } = 500;
}

internal enum AnomalyActionKind
{
    LeftClick,
    RightClick,
    MiddleClick,
    DoubleClick,
    KeyPress,
    Delay
}
