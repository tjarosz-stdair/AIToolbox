using System.Globalization;
using AIToolbox.Ductwork.Contracts;

namespace AIToolbox.Ductwork.Core.Counting;

/// <summary>
/// A register grille on a boot. The register is an ordinary item with <see cref="EntityRecord.ParentEntityId"/> pointing at its boot. It keeps what is its own (type,
/// finish, product, layer, review state, quantity per boot) and takes the rest from the boot whenever it is read, so nothing has to be kept in step when the boot
/// changes. Pure, so every rule can be tested without a database.
/// </summary>
public static class RegisterResolver
{
    /// <summary>The face of a boot size: the first two dimensions, so "12x10x7" gives "12x10". A size with fewer dimensions, or one that is not numbers, is kept as it is.</summary>
    public static string? BootFace(string? size)
    {
        if (string.IsNullOrWhiteSpace(size)) return null;
        var parts = size.Trim().Split(['x', 'X', '×'], StringSplitOptions.TrimEntries);
        if (parts.Length < 3 || parts.Any(p => !decimal.TryParse(p, NumberStyles.Number, CultureInfo.InvariantCulture, out _))) return size.Trim();
        return parts[0] + "x" + parts[1];
    }

    /// <summary>The ids of the parents that items in <paramref name="items"/> point at but that are not in it (a page of a longer list), for the caller to fetch.</summary>
    public static IReadOnlyList<long> MissingParents(IReadOnlyList<EntityRecord> items)
    {
        var have = items.Select(e => e.EntityId).ToHashSet();
        return items.Where(e => e.ParentEntityId is { } p && !have.Contains(p)).Select(e => e.ParentEntityId!.Value).Distinct().ToList();
    }

    /// <summary>
    /// The items as they count and show: each register with its boot's place, building types and counted-or-not state, its size from the boot face when it follows the
    /// boot, and its quantity per boot times the boot's quantity. Items with no parent are returned as they are. <paramref name="extraParents"/> are parents outside the list.
    /// </summary>
    public static IReadOnlyList<EntityRecord> Effective(IReadOnlyList<EntityRecord> items, IEnumerable<EntityRecord>? extraParents = null)
    {
        if (!items.Any(e => e.ParentEntityId is not null)) return items;
        var parents = items.Concat(extraParents ?? []).GroupBy(e => e.EntityId).ToDictionary(g => g.Key, g => g.First());
        var result = new List<EntityRecord>(items.Count);
        foreach (var e in items)
        {
            if (e.ParentEntityId is not { } pid || !parents.TryGetValue(pid, out var boot)) { result.Add(e); continue; }

            var effective = e with
            {
                BuildingTypeId = boot.BuildingTypeId, AppliesToAllBuildingTypes = boot.AppliesToAllBuildingTypes,
                Box = boot.Box, SheetViewId = boot.SheetViewId, ViewId = boot.ViewId, SheetId = boot.SheetId, SheetViewRef = boot.SheetViewRef,
                Size = e.SizeFollowsParent ? BootFace(boot.Size) : e.Size,
                Quantity = e.Quantity * boot.Quantity
            };

            if (boot.ReviewStatus == ReviewStatus.Rejected)
                effective = effective with { ReviewStatus = ReviewStatus.Rejected, DispositionReason = "Its boot was rejected." };
            else if (boot.Disposition != Disposition.Included && e.Disposition == Disposition.Included)
                effective = effective with { Disposition = boot.Disposition, DispositionReason = $"Its boot is {boot.Disposition}." };

            result.Add(effective);
        }

        return result;
    }
}
