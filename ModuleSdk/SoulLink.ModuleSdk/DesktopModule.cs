namespace SoulLink.ModuleSdk;

/// <summary>Entry contract for a public desktop module hosted by the module runner.</summary>
public interface IDesktopModule
{
    ValueTask InitializeAsync(ModuleContext context, CancellationToken cancellationToken);
    ValueTask<ModuleStatusPage> GetStatusPageAsync(CancellationToken cancellationToken);
    ValueTask OnTaskCompletedAsync(ModuleTaskCompletedEvent task, CancellationToken cancellationToken);
    ValueTask StopAsync(CancellationToken cancellationToken);
}

public sealed record ModuleContext(string ModuleId, string ModuleVersion);

public enum ModuleTaskOutcome
{
    Unknown,
    Succeeded,
    Failed,
    Canceled
}

public sealed record ModuleTaskCompletedEvent(
    string RunId,
    string TaskName,
    ModuleTaskOutcome Outcome,
    DateTimeOffset CompletedAt);

public sealed record ModuleStatusPage(string Title, ModuleStatusRow[] Rows)
{
    public const int MaxRows = 32;
    public const int MaxTitleLength = 120;
    public const int MaxLabelLength = 120;
    public const int MaxValueLength = 1024;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Title) || Title.Length > MaxTitleLength)
            throw new InvalidDataException("The status page title is invalid.");
        if (Rows is null || Rows.Length > MaxRows)
            throw new InvalidDataException("The status page rows are invalid.");

        foreach (var row in Rows)
        {
            if (row is null || string.IsNullOrWhiteSpace(row.Label) || row.Label.Length > MaxLabelLength ||
                row.Value is null || row.Value.Length > MaxValueLength)
                throw new InvalidDataException("A status page row is invalid.");
        }
    }
}

public sealed record ModuleStatusRow(string Label, string Value);
