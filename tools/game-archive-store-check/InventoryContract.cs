namespace SoulLink.Services;

// Only the records used at the plugin boundary, matching Services/BgiDataCenter.Inventory.cs.
// The real store, import engine, SQLite driver and both catalog resources are linked by the project.
public static class BgiDataCenter
{
    internal sealed record InventoryItem(string Name, long? Count, long? Change = null);
    internal sealed record InventoryCategory(string Name, int Found, int Total, List<InventoryItem> Items);
    internal sealed record InventoryProfile(string Id, string Name);
    internal sealed record InventoryScan(string Id, string Name, DateTime ScannedAt, double DurationSeconds,
        IReadOnlyList<InventoryCategory> Categories);
    internal sealed record InventoryFeed(int Version, string AccountId, InventoryProfile Profile, bool IsDefault,
        InventoryScan[] Scans);
}
