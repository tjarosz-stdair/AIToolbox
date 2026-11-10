using AIToolbox.Ductwork.Contracts;
using AIToolbox.Ductwork.Core.Drawings;

namespace AIToolbox.Ductwork.Core.Counting;

/// <summary>An area a person marked on a sheet, as the count sheet needs it: what kind it is, which sheet it is on, and its outline in page points.</summary>
public sealed record AreaMark(Guid RegionId, RegionKind Kind, string? Label, string? Reason, Guid SheetPublicId, int PageNo, string? SheetNumber, string? SheetTitle, IReadOnlyList<double[]> Polygon)
{
    public string SheetLabel => string.IsNullOrWhiteSpace(SheetNumber) ? $"Page {PageNo}" : SheetNumber!;

    public static AreaMark Of(SheetRecord sheet, SheetRegionRecord region) =>
        new(region.PublicId, region.Kind, region.Label, region.Reason, sheet.PublicId, sheet.PageNo, sheet.SheetNumber, sheet.Title,
            RunMeasure.FromJson(region.PolygonJson) ?? []);
}

/// <summary>What an area did, so the count sheet can say so instead of leaving items quietly missing.</summary>
public sealed record AreaNote(Guid RegionId, RegionKind Kind, string? Label, string? Reason, string SheetLabel, int Items);

/// <summary>An area marked for its own subtotal: the same lines as the job totals (quantities multiplied out by building type as usual), for the items inside it.</summary>
public sealed record AreaSubtotal(Guid RegionId, string Label, string SheetLabel, IReadOnlyList<TotalLine> Totals)
{
    /// <summary>True while any line in the area is still to be determined or has unverified items.</summary>
    public bool IsComplete => Totals.All(t => t.IsComplete);
}

/// <summary>
/// Which items are inside a marked area. An item is inside when it is on the area's sheet and its box is completely within the outline;
/// a traced run is inside when the point halfway along its length is. Nothing is guessed from a partial overlap.
/// </summary>
public static class AreaGeometry
{
    public static bool Contains(IReadOnlyList<double[]> polygon, double x, double y)
    {
        var inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            double xi = polygon[i][0], yi = polygon[i][1], xj = polygon[j][0], yj = polygon[j][1];
            if (((yi > y) != (yj > y)) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
        }

        return inside;
    }

    /// <summary>The point halfway along a path's length.</summary>
    public static (double X, double Y) Midpoint(IReadOnlyList<double[]> path)
    {
        var half = RunMeasure.LengthPoints(path) / 2;
        double walked = 0;
        for (var i = 1; i < path.Count; i++)
        {
            var seg = Math.Sqrt(Math.Pow(path[i][0] - path[i - 1][0], 2) + Math.Pow(path[i][1] - path[i - 1][1], 2));
            if (seg > 0 && walked + seg >= half)
            {
                var f = (half - walked) / seg;
                return (path[i - 1][0] + f * (path[i][0] - path[i - 1][0]), path[i - 1][1] + f * (path[i][1] - path[i - 1][1]));
            }

            walked += seg;
        }

        return (path[^1][0], path[^1][1]);
    }

    public static bool OnSheet(EntityRecord e, AreaMark area)
    {
        if (e.SheetId is { } id) return id == area.SheetPublicId;
        if (string.IsNullOrWhiteSpace(e.SheetViewRef)) return false;
        var r = Norm(e.SheetViewRef);
        return r == Norm(area.SheetNumber) || r == $"p{area.PageNo}" || r == Norm(area.SheetTitle);
    }

    public static bool IsInside(EntityRecord e, AreaMark area)
    {
        if (area.Polygon.Count < 3 || !OnSheet(e, area)) return false;
        if (e.Path is { Count: >= 2 } path)
        {
            var (x, y) = Midpoint(path);
            return Contains(area.Polygon, x, y);
        }

        if (e.Box is not { } b) return false;
        return Contains(area.Polygon, b.X0, b.Y0) && Contains(area.Polygon, b.X1, b.Y0) && Contains(area.Polygon, b.X1, b.Y1) && Contains(area.Polygon, b.X0, b.Y1);
    }

    // The same as the browser's model.js norm: lower case with all spaces removed, so "M1.6" and "m1.6 " name the same sheet.
    private static string Norm(string? value) => string.Concat((value ?? string.Empty).Where(c => !char.IsWhiteSpace(c))).ToLowerInvariant();
}
