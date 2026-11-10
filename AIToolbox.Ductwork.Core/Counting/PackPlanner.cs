using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AIToolbox.Ductwork.Core.Counting;

/// <summary>What a run's pack count says about the leftover: nothing, a lot of the last pack going to waste, or not enough pack to make the run.</summary>
public enum PackFlag { None, Leftover, Short }

/// <summary>
/// A job's count settings: the waste allowance applied to a line that has none of its own, the leftover (as a share of what is bought) that earns a warning,
/// and the allowances set on particular lines. These are informational; they never change a counted quantity.
/// </summary>
public sealed record CountSettings(decimal DefaultWastePercent, decimal LeftoverFlagPercent, IReadOnlyDictionary<string, decimal> LineWastePercent)
{
    public const decimal StandardLeftoverFlagPercent = 15m;

    public static readonly CountSettings Standard = new(0m, StandardLeftoverFlagPercent, new Dictionary<string, decimal>());

    public decimal WasteFor(string lineKey) => LineWastePercent.TryGetValue(lineKey, out var own) ? own : DefaultWastePercent;

    public bool HasOwnWaste(string lineKey) => LineWastePercent.ContainsKey(lineKey);
}

/// <summary>What the count sheet needs beyond items and building types: the job's products and its settings.</summary>
public sealed record CountContext(IReadOnlyDictionary<long, JobProductRecord> Products, CountSettings Settings)
{
    /// <summary>The areas marked on the job's sheets: left out, count-only, and subtotal areas.</summary>
    public IReadOnlyList<AreaMark> Areas { get; init; } = [];

    public static readonly CountContext Empty = new(new Dictionary<long, JobProductRecord>(), CountSettings.Standard);
}

/// <summary>One traced run as the count sheet sees it, before any pack arithmetic.</summary>
public sealed record RunDetail(Guid EntityId, int Revision, decimal Length, int? PacksOverride, string? PackFlagAck);

/// <summary>One run's packs and what is left over from them.</summary>
public sealed record RunPlan
{
    public Guid EntityId { get; init; }
    public int Revision { get; init; }
    public required string BuildingType { get; init; }
    /// <summary>The run's length in the product's unit, for one building.</summary>
    public decimal Length { get; init; }
    public int? Multiplier { get; init; }
    /// <summary>The length plus the line's waste allowance: what the packs have to cover.</summary>
    public decimal Required { get; init; }
    /// <summary>Packs for one building: the person's own number if they set one, otherwise as many as it takes.</summary>
    public int Packs { get; init; }
    public bool PacksOverridden { get; init; }
    /// <summary>Packs for the whole job (one building's packs times the multiplier), or null while the multiplier is not confirmed.</summary>
    public int? PacksTotal { get; init; }
    public decimal Supplied { get; init; }
    /// <summary>What is left of the last pack (negative when the packs fall short).</summary>
    public decimal Leftover { get; init; }
    public decimal LeftoverPercent { get; init; }
    public PackFlag Flag { get; init; }
    /// <summary>What a person's acknowledgement is matched against. It changes when anything the flag depends on changes, which is what makes an old acknowledgement lapse.</summary>
    public string? FlagSignature { get; init; }
    public bool Acknowledged { get; init; }
}

/// <summary>The arithmetic of packs. Pure, so every rule can be tested without a database.</summary>
public static class PackPlanner
{
    /// <summary>
    /// How many packs a run needs and what is left over. By default a run is rounded up to whole packs. A person may set the number of packs themselves, down as well as up
    /// (for example to make a run from another run's offcut): then the run is flagged short if the packs cannot cover it. A run is flagged when more than
    /// <paramref name="leftoverFlagPercent"/> of what is bought would be left over. An acknowledgement lapses unless it matches the flag as it stands now.
    /// </summary>
    public static RunPlan PlanRun(RunDetail run, string buildingType, int? multiplier, decimal wastePercent, decimal packQuantity, decimal leftoverFlagPercent)
    {
        var required = Math.Round(run.Length * (1m + wastePercent / 100m), 4, MidpointRounding.AwayFromZero);
        var computed = packQuantity > 0 ? (int)Math.Ceiling(required / packQuantity) : 0;
        var packs = run.PacksOverride ?? computed;
        var supplied = packs * packQuantity;
        var leftover = supplied - required;
        var leftoverPercent = supplied > 0 ? Math.Round(leftover / supplied * 100m, 2, MidpointRounding.AwayFromZero) : 0m;
        var flag = supplied < required ? PackFlag.Short : leftoverPercent > leftoverFlagPercent ? PackFlag.Leftover : PackFlag.None;
        var signature = flag == PackFlag.None ? null : Signature(flag, packs, required, packQuantity, leftoverFlagPercent);

        return new RunPlan
        {
            EntityId = run.EntityId, Revision = run.Revision, BuildingType = buildingType, Length = run.Length, Multiplier = multiplier, Required = required, Packs = packs,
            PacksOverridden = run.PacksOverride is not null, PacksTotal = multiplier is { } m ? packs * m : null, Supplied = supplied, Leftover = leftover, LeftoverPercent = leftoverPercent,
            Flag = flag, FlagSignature = signature, Acknowledged = signature is not null && string.Equals(run.PackFlagAck, signature, StringComparison.Ordinal)
        };
    }

    /// <summary>Packs for a quantity that is not a set of runs: rounded up once for the whole line.</summary>
    public static int PacksFor(decimal quantity, decimal wastePercent, decimal packQuantity)
    {
        if (packQuantity <= 0 || quantity <= 0) return 0;
        return (int)Math.Ceiling(Math.Round(quantity * (1m + wastePercent / 100m), 4, MidpointRounding.AwayFromZero) / packQuantity);
    }

    private static string Signature(PackFlag flag, int packs, decimal required, decimal packQuantity, decimal threshold) =>
        string.Create(CultureInfo.InvariantCulture, $"{flag.ToString().ToLowerInvariant()}:{packs}:{required:0.####}:{packQuantity:0.####}:{threshold:0.####}");
}

/// <summary>The text that names a line of the totals, so an allowance set on a line follows it. The same fields the count sheet groups by, plus the product.</summary>
public static class CountLineKey
{
    private const int MaxLength = 440;

    public static string Of(string? category, string? tag, string type, string? size, string? manufacturer, string? model, string? partCode, string unit, long? productId)
    {
        static string N(string? v) => (v ?? string.Empty).Trim().ToLowerInvariant().Replace("|", "/");
        var text = $"{N(category)}|{N(tag)}|{N(type)}|{N(size)}|{N(manufacturer)}|{N(model)}|{N(partCode)}|{unit}|{productId?.ToString(CultureInfo.InvariantCulture) ?? ""}";
        // A key has a length limit in the database. A very long one is replaced by its hash, which names the same line just as exactly.
        return text.Length <= MaxLength ? text : "h:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}
