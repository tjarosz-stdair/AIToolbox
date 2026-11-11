using AIToolbox.Ductwork.Contracts;
using AIToolbox.Ductwork.Core.Drawings;
using Microsoft.Data.SqlClient;

namespace AIToolbox.Ductwork.Core.Counting;

/// <summary>Why a line has no extended quantity. An unknown quantity is shown as to be determined, never as zero.</summary>
public enum ExtendedState
{
    /// <summary>The extended quantity is known: quantity per building times a confirmed multiplier.</summary>
    Known,
    /// <summary>The building type's multiplier is not known or has only been suggested, so the extension cannot be stated.</summary>
    MultiplierUnconfirmed,
    /// <summary>The item is itself undetermined (for example a terminal labeled only with its airflow), so it is listed but not extended or totaled.</summary>
    ItemUndetermined,
    /// <summary>Not part of the quantity: excluded, or furnished by someone else.</summary>
    NotCounted
}

public sealed record CountLine
{
    public string? Category { get; init; }
    public string? Tag { get; init; }
    public required string Type { get; init; }
    public string? Size { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
    public string? CustomerPartCode { get; init; }
    public QuantityUnit Unit { get; init; }
    public Disposition Disposition { get; init; }

    /// <summary>How many of this item one building of this type has.</summary>
    public decimal QuantityPerBuilding { get; init; }
    public int? Multiplier { get; init; }
    /// <summary>Quantity per building times the multiplier. Null unless <see cref="State"/> is Known. Never a silent zero.</summary>
    public decimal? ExtendedQuantity { get; init; }
    public ExtendedState State { get; init; }

    public int EntityCount { get; init; }
    public int VerifiedCount { get; init; }
    public int ProposedCount { get; init; }
    public int StaleCount { get; init; }

    /// <summary>The product the items on this line are bought as, when they have been mapped to one.</summary>
    public long? ProductId { get; init; }
    /// <summary>The traced runs on this line (each with its own length), and the part of the quantity that is not a traced run.</summary>
    public IReadOnlyList<RunDetail> Runs { get; init; } = [];
    public decimal NonRunQuantity { get; init; }
    public IReadOnlyList<Guid> EntityIds { get; init; } = [];
}

public sealed record CountBlock
{
    public long? BuildingTypeId { get; init; }
    public required string Name { get; init; }
    public BuildingKind? Kind { get; init; }
    public int? Multiplier { get; init; }
    public MultiplierSource? MultiplierSource { get; init; }
    public string? MultiplierEvidence { get; init; }
    public bool MultiplierConfirmed { get; init; }
    public bool IsUnassigned => BuildingTypeId is null;
    public required IReadOnlyList<CountLine> Lines { get; init; }
}

/// <summary>A job total: the sum of extended quantities for one item across every building type.</summary>
public sealed record TotalLine
{
    public string? Category { get; init; }
    public string? Tag { get; init; }
    public required string Type { get; init; }
    public string? Size { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
    public string? CustomerPartCode { get; init; }
    public QuantityUnit Unit { get; init; }

    /// <summary>The sum, or null while any contributing building type is unconfirmed: the total is then to be determined, not a partial sum presented as final.</summary>
    public decimal? Total { get; init; }
    /// <summary>The part that is known today, for showing "at least this many".</summary>
    public decimal KnownPart { get; init; }
    public bool IsComplete => Total is not null;
    public IReadOnlyList<string> PendingBuildingTypes { get; init; } = [];
    public int ProposedCount { get; init; }

    // ---- informational: the allowance and packs shown beside the count. They never change Total.

    /// <summary>Names this line so a waste allowance set on it follows it.</summary>
    public string LineKey { get; init; } = "";
    public long? ProductId { get; init; }
    public string? ProductName { get; init; }
    public decimal? PackQuantity { get; init; }
    public QuantityUnit? PackUnit { get; init; }
    /// <summary>The allowance in force for this line: its own if one was set, otherwise the job's default.</summary>
    public decimal WastePercent { get; init; }
    public bool WasteIsDefault { get; init; } = true;
    /// <summary>The total plus the allowance. Null while the total is to be determined.</summary>
    public decimal? CountedWithAllowance { get; init; }
    /// <summary>Packs for the whole line (null with no product, or while the total is to be determined). Runs are rounded one by one; everything else once for the line.</summary>
    public int? Packs { get; init; }
    public IReadOnlyList<RunPlan> Runs { get; init; } = [];
    /// <summary>Flags on this line's runs that nobody has acknowledged yet.</summary>
    public int UnacknowledgedFlags { get; init; }
    /// <summary>The items on this line, so a product can be chosen for all of them at once. Null when there are too many to change in one request.</summary>
    public IReadOnlyList<Guid>? EntityIds { get; init; }
}

/// <summary>The settings the count sheet was drawn with, so the screen can show and change them.</summary>
public sealed record CountSheetSettings(decimal DefaultWastePercent, decimal LeftoverFlagPercent);

/// <summary>Items that cannot be added up yet, listed so they stay visible instead of vanishing from the totals.</summary>
public sealed record OpenItem(string BuildingType, string Type, string? Tag, string? Size, decimal Quantity, QuantityUnit Unit, Disposition Disposition, string Reason);

public sealed record CountSheet
{
    public long JobId { get; init; }
    public required IReadOnlyList<CountBlock> Blocks { get; init; }
    public required IReadOnlyList<TotalLine> Totals { get; init; }
    public required IReadOnlyList<OpenItem> OpenItems { get; init; }
    public IReadOnlyList<string> UnconfirmedBuildingTypes { get; init; } = [];
    /// <summary>The same lines as <see cref="Totals"/> for the items inside each subtotal area. These items are in the job totals too: an area subtotal is a part of the whole, not a separate count.</summary>
    public IReadOnlyList<AreaSubtotal> AreaSubtotals { get; init; } = [];
    /// <summary>What each marked area did to the count, so a left-out item is explained.</summary>
    public IReadOnlyList<AreaNote> AreaNotes { get; init; } = [];
    public CountSheetSettings Settings { get; init; } = new(0m, CountSettings.StandardLeftoverFlagPercent);

    /// <summary>Questions nobody has answered yet. The sheet is not final while any is open, because the answer could change a count.</summary>
    public IReadOnlyList<OpenFinding> OpenFindings { get; init; } = [];

    public bool IsFinal => OpenItems.Count == 0 && OpenFindings.Count == 0 && UnconfirmedBuildingTypes.Count == 0 && Totals.All(t => t.IsComplete) && Totals.All(t => t.ProposedCount == 0);
}

/// <summary>A finding still waiting for a person, listed so it cannot be forgotten.</summary>
public sealed record OpenFinding(Guid FindingId, FindingKind Kind, string Question, string? Item);

/// <summary>
/// Builds the count sheet from building types and entities (plan section 12). It is computed, never
/// stored or typed, so the screen, the Excel file and the PDF cannot disagree. The rules:
/// <list type="bullet">
/// <item>Extended quantity is quantity per building times the building type's confirmed multiplier. A
/// multiplier of zero is a known count and gives zero. An unknown or merely suggested multiplier gives
/// "to be determined", never zero.</item>
/// <item>Units are never added together: EA, LF and SF are separate lines and separate totals.</item>
/// <item>Only items whose disposition is Included and that were not rejected are extended and totaled.
/// Excluded and factory-furnished items are listed but not counted. An undetermined (TBD) item is listed
/// and kept visible in the open items, and is never added into a total.</item>
/// <item>Items with no building type are counted once, in an "unassigned" block, and flagged.</item>
/// <item>A total that depends on an unconfirmed multiplier is to be determined, and names the types holding it up.</item>
/// <item>Proposals count in the totals but are tallied, so a total can say how much of it is unverified.</item>
/// </list>
/// </summary>
public static class CountSheetBuilder
{
    public const string UnassignedName = "Not assigned to a building type";
    /// <summary>How an item that applies to every building type is described where it is listed on its own (it is counted in each type's block).</summary>
    public const string AllBuildingTypesName = "All building types";

    /// <summary>The most items a whole line may have for a product to be chosen for all of them in one request.</summary>
    public const int MaxMappable = 5000;

    public static CountSheet Build(long jobId, IReadOnlyList<BuildingTypeRecord> buildingTypes, IReadOnlyList<EntityRecord> entities, CountContext? context = null)
    {
        context ??= CountContext.Empty;
        if (context.Areas.Count == 0) return BuildCore(jobId, buildingTypes, entities, context);

        // Areas change what is counted without changing any item: an item inside a left-out area (or outside the count-only area of its sheet)
        // is counted as Excluded while the mark exists, and counts again if the mark is removed.
        var (effective, notes) = ApplyAreas(entities, context.Areas);
        var sheet = BuildCore(jobId, buildingTypes, effective, context);
        var subtotals = new List<AreaSubtotal>();
        foreach (var area in context.Areas.Where(a => a.Kind == RegionKind.Subtotal))
        {
            var inside = effective.Where(e => AreaGeometry.IsInside(e, area)).ToList();
            subtotals.Add(new AreaSubtotal(area.RegionId, area.Label ?? "Area", area.SheetLabel, BuildCore(jobId, buildingTypes, inside, context).Totals));
        }

        return sheet with { AreaSubtotals = subtotals, AreaNotes = notes };
    }

    private static (List<EntityRecord> Effective, List<AreaNote> Notes) ApplyAreas(IReadOnlyList<EntityRecord> entities, IReadOnlyList<AreaMark> areas)
    {
        var counted = new Dictionary<Guid, int>();
        var effective = new List<EntityRecord>(entities.Count);
        foreach (var e in entities)
        {
            var current = e;
            if (e.Disposition == Disposition.Included && e.ReviewStatus != ReviewStatus.Rejected)
            {
                var leftOut = areas.FirstOrDefault(a => a.Kind == RegionKind.Exclude && AreaGeometry.IsInside(e, a));
                if (leftOut is not null)
                {
                    current = e with { Disposition = Disposition.Excluded, DispositionReason = $"Inside an area left out of the count: {leftOut.Reason}" };
                    counted[leftOut.RegionId] = counted.GetValueOrDefault(leftOut.RegionId) + 1;
                }
                else
                {
                    // Count-only: on a sheet that has one, whatever is not completely inside one is left out. Items not on any sheet are not touched.
                    var onIncludedSheet = areas.Where(a => a.Kind == RegionKind.Include && AreaGeometry.OnSheet(e, a)).ToList();
                    if (onIncludedSheet.Count > 0 && !onIncludedSheet.Any(a => AreaGeometry.IsInside(e, a)))
                    {
                        current = e with { Disposition = Disposition.Excluded, DispositionReason = "Outside the area marked to count only" };
                        foreach (var a in onIncludedSheet) counted[a.RegionId] = counted.GetValueOrDefault(a.RegionId) + 1;
                    }
                }
            }

            effective.Add(current);
        }

        var notes = areas.Select(a => new AreaNote(a.RegionId, a.Kind, a.Label, a.Reason, a.SheetLabel,
            a.Kind == RegionKind.Subtotal ? effective.Count(e => e.ReviewStatus != ReviewStatus.Rejected && AreaGeometry.IsInside(e, a)) : counted.GetValueOrDefault(a.RegionId))).ToList();
        return (effective, notes);
    }

    private static CountSheet BuildCore(long jobId, IReadOnlyList<BuildingTypeRecord> buildingTypes, IReadOnlyList<EntityRecord> entities, CountContext context)
    {
        var types = buildingTypes.ToDictionary(b => b.BuildingTypeId);
        var blocks = new List<CountBlock>();
        var open = new List<OpenItem>();

        // Rejected items are not part of the sheet at all: a person decided they are not real.
        var live = entities.Where(e => e.ReviewStatus != ReviewStatus.Rejected).ToList();

        foreach (var type in buildingTypes.OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase))
        {
            // An item that applies to every building type is counted once in each, with that type's own multiplier.
            var items = live.Where(e => e.BuildingTypeId == type.BuildingTypeId || e.AppliesToAllBuildingTypes).ToList();
            var lines = BuildLines(items, type.Multiplier, type.Confirmed);
            blocks.Add(new CountBlock
            {
                BuildingTypeId = type.BuildingTypeId,
                Name = type.Name,
                Kind = type.Kind,
                Multiplier = type.Multiplier,
                MultiplierSource = type.MultiplierSource,
                MultiplierEvidence = type.MultiplierEvidence,
                MultiplierConfirmed = type.Confirmed,
                Lines = lines
            });
        }

        var orphans = live.Where(e => e.AppliesToAllBuildingTypes ? types.Count == 0 : e.BuildingTypeId is null || !types.ContainsKey(e.BuildingTypeId.Value)).ToList();   // "all" with no building types has nowhere to go yet
        if (orphans.Count > 0)
        {
            // Counted once. Having no building type is itself something to fix, so the block says so.
            blocks.Add(new CountBlock
            {
                Name = UnassignedName,
                Multiplier = 1,
                MultiplierConfirmed = true,
                Lines = BuildLines(orphans, 1, confirmed: true)
            });
        }

        foreach (var block in blocks)
        {
            foreach (var line in block.Lines)
            {
                if (line.State == ExtendedState.ItemUndetermined)
                    open.Add(new OpenItem(block.Name, line.Type, line.Tag, line.Size, line.QuantityPerBuilding, line.Unit, line.Disposition,
                        "Undetermined: needs a decision before it can be counted."));
            }
        }

        var unconfirmed = blocks
            .Where(b => !b.IsUnassigned && !b.MultiplierConfirmed && b.Lines.Any(l => l.State == ExtendedState.MultiplierUnconfirmed))
            .Select(b => b.Name)
            .ToList();

        return new CountSheet
        {
            JobId = jobId,
            Blocks = blocks,
            Totals = BuildTotals(blocks, context),
            OpenItems = open,
            UnconfirmedBuildingTypes = unconfirmed,
            Settings = new CountSheetSettings(context.Settings.DefaultWastePercent, context.Settings.LeftoverFlagPercent)
        };
    }

    private static List<CountLine> BuildLines(List<EntityRecord> items, int? multiplier, bool confirmed)
    {
        return items
            .GroupBy(e => new LineKey(Norm(e.Category), Norm(e.Tag), e.Type.Trim().ToLowerInvariant(), Norm(e.Size), Norm(e.Manufacturer), Norm(e.Model),
                Norm(e.CustomerPartCode), e.Unit, e.Disposition, e.JobProductId))
            .Select(g =>
            {
                var first = g.First();
                var perBuilding = g.Sum(e => e.Quantity);
                var counted = first.Disposition == Disposition.Included;
                var (state, extended) = counted
                    ? Extend(perBuilding, multiplier, confirmed)
                    : (first.Disposition == Disposition.TBD ? ExtendedState.ItemUndetermined : ExtendedState.NotCounted, (decimal?)null);

                return new CountLine
                {
                    Category = first.Category,
                    Tag = first.Tag,
                    Type = first.Type,
                    Size = first.Size,
                    Manufacturer = first.Manufacturer,
                    Model = first.Model,
                    CustomerPartCode = first.CustomerPartCode,
                    Unit = first.Unit,
                    Disposition = first.Disposition,
                    QuantityPerBuilding = perBuilding,
                    Multiplier = multiplier,
                    ExtendedQuantity = extended,
                    State = state,
                    EntityCount = g.Count(),
                    VerifiedCount = g.Count(e => e.ReviewStatus is ReviewStatus.Verified or ReviewStatus.Manual),
                    ProposedCount = g.Count(e => e.ReviewStatus == ReviewStatus.Proposed),
                    StaleCount = g.Count(e => e.IsStale),
                    ProductId = first.JobProductId,
                    Runs = g.Where(e => e.PathJson is not null).Select(e => new RunDetail(e.PublicId, e.Revision, e.Quantity, e.PacksOverride, e.PackFlagAck)).ToList(),
                    NonRunQuantity = g.Where(e => e.PathJson is null).Sum(e => e.Quantity),
                    EntityIds = g.Select(e => e.PublicId).ToList()
                };
            })
            .OrderBy(l => l.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.Type, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.Size, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.Tag, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.Unit)
            .ThenBy(l => l.Disposition)
            .ToList();
    }

    private static (ExtendedState, decimal?) Extend(decimal perBuilding, int? multiplier, bool confirmed) =>
        confirmed && multiplier is { } m
            ? (ExtendedState.Known, perBuilding * m)
            : (ExtendedState.MultiplierUnconfirmed, null);

    private static List<TotalLine> BuildTotals(List<CountBlock> blocks, CountContext context)
    {
        var rows = blocks.SelectMany(b => b.Lines.Where(l => l.Disposition == Disposition.Included).Select(l => (Block: b, Line: l)));

        return rows
            .GroupBy(r => new LineKey(Norm(r.Line.Category), Norm(r.Line.Tag), r.Line.Type.Trim().ToLowerInvariant(), Norm(r.Line.Size), Norm(r.Line.Manufacturer),
                Norm(r.Line.Model), Norm(r.Line.CustomerPartCode), r.Line.Unit, Disposition.Included, r.Line.ProductId))
            .Select(g =>
            {
                var first = g.First().Line;
                var pending = g.Where(x => x.Line.State != ExtendedState.Known).Select(x => x.Block.Name).Distinct().Order().ToList();
                var known = g.Where(x => x.Line.State == ExtendedState.Known).Sum(x => x.Line.ExtendedQuantity!.Value);
                decimal? total = pending.Count == 0 ? known : null;

                // The allowance and packs: shown beside the count, never added to it.
                var key = CountLineKey.Of(first.Category, first.Tag, first.Type, first.Size, first.Manufacturer, first.Model, first.CustomerPartCode, first.Unit.ToString(), first.ProductId);
                var waste = context.Settings.WasteFor(key);
                JobProductRecord? product = first.ProductId is { } pid && context.Products.TryGetValue(pid, out var found) ? found : null;
                var runs = new List<RunPlan>();
                decimal otherKnown = 0;
                foreach (var x in g)
                {
                    int? multiplier = x.Line.State == ExtendedState.Known ? x.Line.Multiplier : null;
                    if (product is not null)
                        foreach (var run in x.Line.Runs)
                            runs.Add(PackPlanner.PlanRun(run, x.Block.Name, multiplier, waste, product.PackQuantity, context.Settings.LeftoverFlagPercent));
                    if (multiplier is { } m) otherKnown += x.Line.NonRunQuantity * m;
                }

                int? packs = product is not null && total is not null ? runs.Sum(r => r.PacksTotal ?? 0) + PackPlanner.PacksFor(otherKnown, waste, product.PackQuantity) : null;
                var ids = g.SelectMany(x => x.Line.EntityIds).ToList();

                return new TotalLine
                {
                    LineKey = key,
                    ProductId = first.ProductId,
                    ProductName = product?.Name,
                    PackQuantity = product?.PackQuantity,
                    PackUnit = product?.PackUnit,
                    WastePercent = waste,
                    WasteIsDefault = !context.Settings.HasOwnWaste(key),
                    CountedWithAllowance = total is null ? null : Math.Round(total.Value * (1m + waste / 100m), 4, MidpointRounding.AwayFromZero),
                    Packs = packs,
                    Runs = runs,
                    UnacknowledgedFlags = runs.Count(r => r.Flag != PackFlag.None && !r.Acknowledged),
                    EntityIds = ids.Count <= MaxMappable ? ids : null,
                    Category = first.Category,
                    Tag = first.Tag,
                    Type = first.Type,
                    Size = first.Size,
                    Manufacturer = first.Manufacturer,
                    Model = first.Model,
                    CustomerPartCode = first.CustomerPartCode,
                    Unit = first.Unit,
                    KnownPart = known,
                    Total = total,
                    PendingBuildingTypes = pending,
                    ProposedCount = g.Sum(x => x.Line.ProposedCount)
                };
            })
            .OrderBy(t => t.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Type, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Size, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Tag, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Unit)
            .ToList();
    }

    private static string Norm(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant();

    private readonly record struct LineKey(string Category, string Tag, string Type, string Size, string Manufacturer, string Model, string PartCode, QuantityUnit Unit, Disposition Disposition, long? ProductId);
}

public sealed class CountSheetRepository
{
    private readonly Func<CancellationToken, Task<SqlConnection>> _open;

    public CountSheetRepository(Func<CancellationToken, Task<SqlConnection>> openConnection) => _open = openConnection;

    public CountSheetRepository(string connectionString)
        : this(async ct =>
        {
            var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(ct);
            return connection;
        })
    {
    }

    /// <summary>Reads the building types and entities of one job in one transaction and builds the sheet.</summary>
    public async Task<CountSheet> BuildAsync(long jobId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _open(cancellationToken);
        // Repeatable read, so a change made between the two reads cannot give a sheet that matches neither state.
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        var types = await BuildingTypeRepository.ListAsync(connection, tx, jobId, cancellationToken);
        var entities = await EntityRepository.ListAsync(connection, tx, jobId, new EntityFilter(), cancellationToken);
        var findings = await FindingRepository.ListOpenAsync(connection, tx, jobId, cancellationToken);
        var products = await JobProductRepository.ListAsync(connection, tx, jobId, cancellationToken);
        var settings = await CountSettingsRepository.ReadAsync(connection, tx, jobId, cancellationToken);
        var sheets = await SheetRepository.ListForJobAsync(connection, tx, jobId, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        var areas = sheets.SelectMany(s => s.Regions.Select(r => AreaMark.Of(s, r))).ToList();
        return CountSheetBuilder.Build(jobId, types, entities, new CountContext(products.ToDictionary(p => p.ProductId), settings) { Areas = areas }) with
        {
            OpenFindings = findings.Select(f => new OpenFinding(f.PublicId, f.Kind, f.Question, f.Item)).ToList()
        };
    }
}
