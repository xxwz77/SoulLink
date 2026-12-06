using System;

namespace SoulLink.Models;

public sealed record RdpPauseMaskOptions
{
    internal const int MaximumTextLength = 160;
    internal static RdpPauseMaskOptions Default { get; } = new();

    public bool Enabled { get; init; } = true;
    public bool UseImage { get; init; }
    public string Color { get; init; } = "";
    public string Text { get; init; } = "";
    public bool ShowText { get; init; } = true;
    public string TextColor { get; init; } = "";
    public Guid ImageRevision { get; init; }
}
