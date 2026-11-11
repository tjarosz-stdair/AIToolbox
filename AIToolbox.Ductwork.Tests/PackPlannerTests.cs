using AIToolbox.Ductwork.Contracts;
using AIToolbox.Ductwork.Core.Counting;

namespace AIToolbox.Ductwork.Tests;

public class PackPlannerTests
{
    private static long _id = 1000;

    private static RunDetail Run(decimal length, int? packs = null, string? ack = null) => new(Guid.NewGuid(), 1, length, packs, ack);

    private static RunPlan Plan(RunDetail run, decimal pack = 25, decimal waste = 0, decimal threshold = 15, int? multiplier = 1) =>
        PackPlanner.PlanRun(run, "Type 4", multiplier, waste, pack, threshold);

    // ---- one run

    [Fact]
    public void A_short_run_takes_one_bag_and_flags_the_leftover_because_most_of_the_bag_is_wasted()
    {
        var plan = Plan(Run(18.7m));
        Assert.Equal((1, 25m, 6.3m, 25.2m, PackFlag.Leftover), (plan.Packs, plan.Supplied, plan.Leftover, plan.LeftoverPercent, plan.Flag));
        Assert.False(plan.PacksOverridden);
        Assert.Equal("leftover:1:18.7:25:15", plan.FlagSignature);
    }

    [Fact]
    public void A_run_a_little_over_a_bag_rounds_up_to_two_and_flags_that_nearly_half_is_wasted_until_the_person_rounds_down_which_flags_it_short()
    {
        var up = Plan(Run(27.5m));
        Assert.Equal((2, 50m, 22.5m, 45m, PackFlag.Leftover), (up.Packs, up.Supplied, up.Leftover, up.LeftoverPercent, up.Flag));

        // The person decides one bag will do, the extra 2.5 ft coming from another run's offcut. The run is short and says so.
        var down = Plan(Run(27.5m, packs: 1));
        Assert.Equal((1, true, 25m, -2.5m, PackFlag.Short), (down.Packs, down.PacksOverridden, down.Supplied, down.Leftover, down.Flag));
        Assert.Equal("short:1:27.5:25:15", down.FlagSignature);
    }

    [Theory]
    [InlineData(25, 1, PackFlag.None)]           // exact fit
    [InlineData(24.5, 1, PackFlag.None)]         // 2% left
    [InlineData(21.25, 1, PackFlag.None)]        // exactly 15% left is not more than 15%
    [InlineData(21.2, 1, PackFlag.Leftover)]     // 15.2% left is
    [InlineData(50, 2, PackFlag.None)]
    [InlineData(0, 0, PackFlag.None)]            // nothing to cover, nothing to buy
    public void Rounding_up_flags_only_what_is_more_than_the_threshold(double length, int packs, PackFlag flag)
    {
        var plan = Plan(Run((decimal)length));
        Assert.Equal((packs, flag), (plan.Packs, plan.Flag));
    }

    [Fact]
    public void The_waste_allowance_is_added_before_rounding_and_the_threshold_is_the_jobs()
    {
        // 22 ft + 10% = 24.2 ft: still one bag, with 0.8 ft (3.2%) left.
        var ok = Plan(Run(22m), waste: 10);
        Assert.Equal((24.2m, 1, PackFlag.None), (ok.Required, ok.Packs, ok.Flag));
        // 23 ft + 10% = 25.3 ft: just over a bag, so two, and most of the second is waste.
        var over = Plan(Run(23m), waste: 10);
        Assert.Equal((25.3m, 2, PackFlag.Leftover), (over.Required, over.Packs, over.Flag));
        // A stricter job warns sooner, a looser one later.
        Assert.Equal(PackFlag.Leftover, Plan(Run(24m), threshold: 3).Flag);
        Assert.Equal(PackFlag.None, Plan(Run(18.7m), threshold: 30).Flag);
        Assert.Equal(PackFlag.None, Plan(Run(18.7m), threshold: 100).Flag);
    }

    [Fact]
    public void Packs_for_the_whole_job_are_per_building_packs_times_the_multiplier_and_unknown_while_the_multiplier_is()
    {
        Assert.Equal(2 * 26, Plan(Run(27.5m), multiplier: 26).PacksTotal);
        Assert.Equal(0, Plan(Run(27.5m), multiplier: 0).PacksTotal);
        Assert.Null(Plan(Run(27.5m), multiplier: null).PacksTotal);
    }

    [Fact]
    public void An_override_of_zero_or_a_bigger_number_is_the_persons_choice_and_zero_packs_for_a_real_run_is_short()
    {
        Assert.Equal(PackFlag.Short, Plan(Run(10m, packs: 0)).Flag);
        var more = Plan(Run(10m, packs: 3));
        Assert.Equal((3, 75m, PackFlag.Leftover), (more.Packs, more.Supplied, more.Flag));
        Assert.Equal(PackFlag.None, Plan(Run(0m, packs: 0)).Flag);
    }

    [Fact]
    public void An_acknowledgement_quiets_the_flag_only_while_nothing_it_depends_on_has_changed()
    {
        var flagged = Plan(Run(27.5m, packs: 1));
        Assert.False(flagged.Acknowledged);

        var acknowledged = Plan(Run(27.5m, packs: 1, ack: flagged.FlagSignature));
        Assert.True(acknowledged.Acknowledged);
        Assert.Equal(PackFlag.Short, acknowledged.Flag);                                                  // still short, just accepted

        // Anything the flag depends on changing brings it back: the length, the number of packs, the pack size, the allowance, the threshold.
        string? ack = flagged.FlagSignature;
        Assert.False(Plan(Run(28m, packs: 1, ack: ack)).Acknowledged);
        Assert.False(Plan(Run(27.5m, packs: 2, ack: ack)).Acknowledged);
        Assert.False(Plan(Run(27.5m, packs: 1, ack: ack), pack: 20).Acknowledged);
        Assert.False(Plan(Run(27.5m, packs: 1, ack: ack), waste: 5).Acknowledged);
        Assert.False(Plan(Run(27.5m, packs: 1, ack: ack), threshold: 10).Acknowledged);
        // An acknowledgement of one kind of flag does not hide the other kind.
        Assert.False(Plan(Run(27.5m, ack: flagged.FlagSignature)).Acknowledged);                          // now rounded up (a leftover flag) but acknowledged as short
        // A run with no flag has no signature, so a stale acknowledgement means nothing.
        Assert.Null(Plan(Run(25m, ack: "short:1:27.5:25:15")).FlagSignature);
        Assert.False(Plan(Run(25m, ack: "short:1:27.5:25:15")).Acknowledged);
    }

    [Fact]
    public void Packs_for_a_quantity_that_is_not_a_run_are_rounded_up_once_for_the_whole_line()
    {
        Assert.Equal(6, PackPlanner.PacksFor(128m, 0, 25));
        Assert.Equal(6, PackPlanner.PacksFor(128m, 10, 25));       // 140.8 / 25 = 5.6
        Assert.Equal(8, PackPlanner.PacksFor(160m, 10, 25));       // 176 / 25 = 7.04, and a seventh bag is not enough
        Assert.Equal(7, PackPlanner.PacksFor(7m, 0, 1));           // sold each: no pack, the count itself
        Assert.Equal(8, PackPlanner.PacksFor(7m, 10, 1));          // 7.7 rounds up to a whole each
        Assert.Equal(11, PackPlanner.PacksFor(10m, 10, 1));        // ten boots plus a tenth is eleven
        Assert.Equal(0, PackPlanner.PacksFor(0m, 10, 25));
        Assert.Equal(0, PackPlanner.PacksFor(5m, 0, 0));
    }

    // ---- the line key

    [Fact]
    public void A_line_key_ignores_case_and_spacing_names_the_product_and_stays_short_enough_to_store()
    {
        var a = CountLineKey.Of(" Duct ", null, "Flex duct", "7IN", null, null, null, "LF", 4);
        Assert.Equal(a, CountLineKey.Of("duct", "", "FLEX DUCT ", "7in", "", null, " ", "LF", 4));
        Assert.NotEqual(a, CountLineKey.Of("duct", null, "Flex duct", "7in", null, null, null, "LF", null));       // another product (or none) is another line
        Assert.NotEqual(a, CountLineKey.Of("duct", null, "Flex duct", "7in", null, null, null, "EA", 4));
        Assert.NotEqual(CountLineKey.Of("a|b", null, "c", null, null, null, null, "EA", null), CountLineKey.Of("a", null, "b|c", null, null, null, null, "EA", null));   // a separator in a value cannot fake another line
        var huge = CountLineKey.Of(null, null, new string('x', 900), null, null, null, null, "EA", null);
        Assert.StartsWith("h:", huge);
        Assert.True(huge.Length <= 450);
        Assert.Equal(huge, CountLineKey.Of(null, null, new string('X', 900), null, null, null, null, "EA", null));
    }

    // ---- on the count sheet

    private static BuildingTypeRecord Type(string name, int? multiplier, bool confirmed = true) => new()
    {
        BuildingTypeId = Interlocked.Increment(ref _id), Name = name, Kind = BuildingKind.UnitType, Multiplier = multiplier, JobId = 1, CreatedBy = "t", Confirmed = confirmed,
        MultiplierSource = multiplier is null ? null : confirmed ? MultiplierSource.Manual : MultiplierSource.Suggested
    };

    private static JobProductRecord Bag(long id = 1, decimal pack = 25, string name = "7in flex, 25 ft bag", QuantityUnit unit = QuantityUnit.LF) =>
        new() { ProductId = id, JobId = 1, Name = name, PackQuantity = pack, PackUnit = unit, IsActive = true, CreatedBy = "t", Revision = 1 };

    private static EntityRecord Duct(BuildingTypeRecord type, decimal length, long? product = 1, int? packs = null, string? ack = null, bool traced = true, string kind = "Flex duct", string size = "7in") => new()
    {
        EntityId = Interlocked.Increment(ref _id), PublicId = Guid.NewGuid(), JobId = 1, BuildingTypeId = type.BuildingTypeId, DetectionId = "d" + _id, Type = kind, Size = size, Quantity = length, Unit = QuantityUnit.LF,
        Disposition = Disposition.Included, ReviewStatus = ReviewStatus.Manual, Method = DetectionMethod.Manual, Revision = 1, PathJson = traced ? "[[0,0],[1,0]]" : null,
        JobProductId = product, PacksOverride = packs, PackFlagAck = ack
    };

    private static CountContext Context(decimal defaultWaste = 0, decimal threshold = 15, Dictionary<string, decimal>? lines = null, params JobProductRecord[] products) =>
        new(products.ToDictionary(p => p.ProductId), new CountSettings(defaultWaste, threshold, lines ?? []));

    [Fact]
    public void The_totals_add_up_length_per_product_and_work_out_packs_per_run_across_building_types()
    {
        var typeA = Type("Type A", 2);
        var typeB = Type("Type B", 3);
        // Type A has an 18.7 ft run and a 27.5 ft run; Type B has a 40 ft run. Packs are per run, per building, then multiplied.
        var items = new[] { Duct(typeA, 18.7m), Duct(typeA, 27.5m), Duct(typeB, 40m) };
        var sheet = CountSheetBuilder.Build(1, [typeA, typeB], items, Context(products: Bag()));

        var line = Assert.Single(sheet.Totals);
        Assert.Equal(("7in", "7in flex, 25 ft bag", 1L), (line.Size, line.ProductName, line.ProductId));
        Assert.Equal(2 * (18.7m + 27.5m) + 3 * 40m, line.Total);                                            // counted length is untouched
        Assert.Equal(line.Total, line.CountedWithAllowance);                                                // no allowance
        // Type A: 1 + 2 = 3 packs per building x 2; Type B: 2 packs per building x 3.
        Assert.Equal(3 * 2 + 2 * 3, line.Packs);
        Assert.Equal(3, line.Runs.Count);
        Assert.All(line.Runs, r => Assert.NotNull(r.PacksTotal));
        // 18.7 ft in one bag leaves 25%, 27.5 ft in two leaves 45%, and 40 ft in two leaves 20%: all more than the 15% threshold, none acknowledged yet.
        Assert.Equal([1, 2, 2], line.Runs.Select(r => r.Packs));
        Assert.All(line.Runs, r => Assert.Equal(PackFlag.Leftover, r.Flag));
        Assert.Equal(3, line.UnacknowledgedFlags);
    }

    [Fact]
    public void Flags_are_counted_until_acknowledged_and_an_acknowledgement_lapses_with_the_numbers()
    {
        var type = Type("Type A", 1);
        var run = Duct(type, 27.5m);
        var first = CountSheetBuilder.Build(1, [type], [run], Context(products: Bag())).Totals.Single();
        Assert.Equal((1, PackFlag.Leftover, false), (first.UnacknowledgedFlags, first.Runs[0].Flag, first.Runs[0].Acknowledged));

        var acked = CountSheetBuilder.Build(1, [type], [run with { PackFlagAck = first.Runs[0].FlagSignature }], Context(products: Bag())).Totals.Single();
        Assert.Equal((0, PackFlag.Leftover, true), (acked.UnacknowledgedFlags, acked.Runs[0].Flag, acked.Runs[0].Acknowledged));

        // The same acknowledgement under a different allowance no longer matches, so the flag is back.
        var key = acked.LineKey;
        var changed = CountSheetBuilder.Build(1, [type], [run with { PackFlagAck = first.Runs[0].FlagSignature }], Context(lines: new() { [key] = 10m }, products: Bag())).Totals.Single();
        Assert.Equal((1, 10m, false), (changed.UnacknowledgedFlags, changed.WastePercent, changed.WasteIsDefault));

        // Rounded down by hand it is short; accepted, then it is grey.
        var down = CountSheetBuilder.Build(1, [type], [run with { PacksOverride = 1 }], Context(products: Bag())).Totals.Single();
        Assert.Equal((PackFlag.Short, 1, 1), (down.Runs[0].Flag, down.Runs[0].Packs, down.UnacknowledgedFlags));
    }

    [Fact]
    public void An_unconfirmed_multiplier_leaves_packs_to_be_determined_never_a_partial_figure()
    {
        var known = Type("Type A", 2);
        var pending = Type("Type B", null, confirmed: false);
        var sheet = CountSheetBuilder.Build(1, [known, pending], [Duct(known, 30m), Duct(pending, 30m)], Context(products: Bag()));
        var line = Assert.Single(sheet.Totals);
        Assert.Null(line.Total);
        Assert.Null(line.CountedWithAllowance);
        Assert.Null(line.Packs);
        Assert.Contains(line.Runs, r => r.PacksTotal is null);
        Assert.False(sheet.IsFinal);
    }

    [Fact]
    public void Waste_is_the_lines_own_or_the_jobs_default_and_is_shown_beside_the_count_without_changing_it()
    {
        var type = Type("Type A", 1);
        var items = new[] { Duct(type, 100m, kind: "Flex duct", size: "7in"), Duct(type, 40m, kind: "Flex duct", size: "4in") };
        var keyFor7 = CountLineKey.Of(null, null, "Flex duct", "7in", null, null, null, "LF", 1);
        var sheet = CountSheetBuilder.Build(1, [type], items, Context(defaultWaste: 5, lines: new() { [keyFor7] = 12m }, products: Bag()));

        var seven = sheet.Totals.Single(t => t.Size == "7in");
        var four = sheet.Totals.Single(t => t.Size == "4in");
        Assert.Equal((100m, 12m, false, 112m), (seven.Total, seven.WastePercent, seven.WasteIsDefault, seven.CountedWithAllowance));
        Assert.Equal((40m, 5m, true, 42m), (four.Total, four.WastePercent, four.WasteIsDefault, four.CountedWithAllowance));
        Assert.Equal((5m, 15m), (sheet.Settings.DefaultWastePercent, sheet.Settings.LeftoverFlagPercent));
    }

    [Fact]
    public void Items_that_are_not_traced_runs_and_items_with_no_product_are_handled_without_pretending()
    {
        var type = Type("Type A", 2);
        // 128 ft entered by hand as one quantity (not a traced run) is rounded up once for the line, per building.
        var hand = CountSheetBuilder.Build(1, [type], [Duct(type, 64m, traced: false)], Context(products: Bag())).Totals.Single();
        Assert.Equal((128m, 0, 6), (hand.Total, hand.Runs.Count, hand.Packs));
        // No product, no packs: the count stands alone, and the same item with a product is a different line.
        var plain = CountSheetBuilder.Build(1, [type], [Duct(type, 64m, product: null, traced: false)], Context(products: Bag())).Totals.Single();
        Assert.Equal((128m, null, null), (plain.Total, plain.Packs, plain.ProductId));
        var both = CountSheetBuilder.Build(1, [type], [Duct(type, 10m, product: null, traced: false), Duct(type, 10m, traced: false)], Context(products: Bag()));
        Assert.Equal(2, both.Totals.Count);
        Assert.NotEqual(both.Totals[0].LineKey, both.Totals[1].LineKey);
        // The existing behaviour is unchanged when no context is given at all.
        var old = CountSheetBuilder.Build(1, [type], [Duct(type, 10m, product: null, traced: false)]).Totals.Single();
        Assert.Equal((20m, 0m, true, null), (old.Total, old.WastePercent, old.WasteIsDefault, old.Packs));
    }

    [Fact]
    public void A_line_lists_its_items_for_mapping_unless_there_are_too_many_for_one_request()
    {
        var type = Type("Type A", 1);
        var items = Enumerable.Range(0, 3).Select(_ => Duct(type, 5m, product: null, traced: false)).ToList();
        var line = CountSheetBuilder.Build(1, [type], items).Totals.Single();
        Assert.Equal(items.Select(i => i.PublicId).Order(), line.EntityIds!.Order());

        var many = Enumerable.Range(0, CountSheetBuilder.MaxMappable + 1).Select(_ => Duct(type, 1m, product: null, traced: false)).ToList();
        Assert.Null(CountSheetBuilder.Build(1, [type], many).Totals.Single().EntityIds);                    // not silently cut short
    }
}
