using System;
using System.Collections.Generic;
using System.Linq;

namespace SoulLink.Services;

internal static class ModuleLayoutSettings
{
    internal const string RepositoryCategories = "module-repository:categories";
    internal const string ClientCategory = "clients";

    internal static event Action? Changed;

    internal static string[] PinnedIds() => DistinctIds(App.Config.Settings.DesktopPinnedModuleIds).ToArray();

    internal static void SetPinned(string id, bool pinned)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        var ids = PinnedIds().ToList();
        if (pinned)
        {
            if (ids.Contains(id, StringComparer.Ordinal)) return;
            ids.Add(id);
        }
        else if (!ids.Remove(id)) return;

        App.Config.Settings.DesktopPinnedModuleIds = ids;
        Save();
    }

    internal static string[] Order(string region, IEnumerable<string> defaultIds)
    {
        var defaults = DistinctIds(defaultIds).ToArray();
        var saved = SavedOrder(region);
        if (saved == null) return defaults;
        var visible = defaults.ToHashSet(StringComparer.Ordinal);
        var ordered = DistinctIds(saved.Where(visible.Contains).Concat(defaults)).ToList();
        // Older layouts have no client tab. Use the same initial position for rendering and the first drag.
        if (region == RepositoryCategories && visible.Contains("soullink") &&
            !saved.Contains(ClientCategory) && ordered.Remove(ClientCategory))
            ordered.Insert(ordered.IndexOf("soullink") + 1, ClientCategory);
        return ordered.ToArray();
    }

    internal static bool Move(string region, string id, string anchor, bool after, IEnumerable<string> defaultIds)
    {
        if (id == anchor) return false;
        var before = Order(region, defaultIds);
        var moved = before.ToList();
        if (!moved.Contains(anchor, StringComparer.Ordinal) || !moved.Remove(id)) return false;
        moved.Insert(moved.IndexOf(anchor) + (after ? 1 : 0), id);
        if (moved.SequenceEqual(before, StringComparer.Ordinal)) return false;

        var visible = before.ToHashSet(StringComparer.Ordinal);
        var remaining = new Queue<string>(moved);
        // Keep empty slots for modules that are temporarily unavailable during a hot update or sign-out.
        var complete = DistinctIds(SavedOrder(region))
            .Select(saved => visible.Contains(saved) ? remaining.Dequeue() : saved).ToList();
        complete.AddRange(remaining);
        (App.Config.Settings.DesktopModuleOrder ??= new(StringComparer.Ordinal))[region] = complete;
        Save();
        return true;
    }

    internal static bool HasOrder(string region) => SavedOrder(region) is { Count: > 0 };

    internal static void Reset(string region)
    {
        if (App.Config.Settings.DesktopModuleOrder?.Remove(region) == true) Save();
    }

    private static List<string>? SavedOrder(string region) => App.Config.Settings.DesktopModuleOrder?.GetValueOrDefault(region);

    private static IEnumerable<string> DistinctIds(IEnumerable<string>? ids)
        => (ids ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal);

    private static void Save()
    {
        ConfigStore.Save(App.Config);
        Changed?.Invoke();
    }
}
