using System.Globalization;
using System.Text.Json;
using AIToolbox.Ductwork.Contracts;
using AIToolbox.Ductwork.Core.Jobs;

namespace AIToolbox.Ductwork.Core.Counting;

/// <summary>
/// Measuring a traced duct run (a polyline on a sheet). A run is stored as its points, in the same page space as boxes (PDF points after rotation,
/// origin top-left), and its length is worked out from them and the view's scale: points / 72 gives drawn inches, times the scale ratio gives real
/// inches, divided by 12 gives feet. The same arithmetic is in the browser (geometry.js feetFor), so what a person sees while tracing is what is saved.
/// A scale is never assumed: a run on a view with no confirmed scale cannot be measured.
/// </summary>
public static class RunMeasure
{
    public const int MaxPoints = 500;
    private const double Limit = 1_000_000;           // far larger than any drawing sheet (in points), so a garbage value is refused rather than stored

    public static IReadOnlyList<double[]> Validate(IReadOnlyList<double[]>? path)
    {
        if (path is null || path.Count < 2) throw new JobRuleViolationException("A run needs at least two points.");
        if (path.Count > MaxPoints) throw new JobRuleViolationException($"A run can have at most {MaxPoints} points.");
        foreach (var p in path)
        {
            if (p is null || p.Length != 2 || !double.IsFinite(p[0]) || !double.IsFinite(p[1]) || Math.Abs(p[0]) > Limit || Math.Abs(p[1]) > Limit)
                throw new JobRuleViolationException("A run's points must be pairs of numbers on the sheet.");
        }

        return path;
    }

    /// <summary>The length of the line through the points, in PDF points.</summary>
    public static double LengthPoints(IReadOnlyList<double[]> path)
    {
        double total = 0;
        for (var i = 1; i < path.Count; i++) total += Math.Sqrt(Math.Pow(path[i][0] - path[i - 1][0], 2) + Math.Pow(path[i][1] - path[i - 1][1], 2));
        return total;
    }

    /// <summary>Real length in feet for a view whose scale is <paramref name="ratio"/> (real inches per drawn inch: 48 means 1/4 inch = 1 foot).</summary>
    public static double Feet(IReadOnlyList<double[]> path, double ratio)
    {
        if (!(ratio > 0) || double.IsInfinity(ratio)) throw new JobRuleViolationException("This view has no confirmed scale, so a run on it cannot be measured. Set or calibrate the scale first.");
        return LengthPoints(path) / 72.0 * ratio / 12.0;
    }

    /// <summary>The length as it is stored: feet to two decimals, because a person reads a length off a drawing to about that precision.</summary>
    public static decimal StoredFeet(IReadOnlyList<double[]> path, double ratio) => Math.Round((decimal)Feet(path, ratio), 2, MidpointRounding.AwayFromZero);

    public static BoundingBox BoxOf(IReadOnlyList<double[]> path) =>
        new(path.Min(p => p[0]), path.Min(p => p[1]), path.Max(p => p[0]), path.Max(p => p[1]));

    public static string ToJson(IReadOnlyList<double[]> path) =>
        "[" + string.Join(",", path.Select(p => $"[{p[0].ToString("R", CultureInfo.InvariantCulture)},{p[1].ToString("R", CultureInfo.InvariantCulture)}]")) + "]";

    /// <summary>The points of a stored path, or null if there is none or it cannot be read.</summary>
    public static IReadOnlyList<double[]>? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<double[][]>(json); }
        catch (JsonException) { return null; }
    }
}
