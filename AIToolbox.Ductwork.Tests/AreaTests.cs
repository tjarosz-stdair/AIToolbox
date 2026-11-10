using AIToolbox.Ductwork.Contracts;
using AIToolbox.Ductwork.Core.Counting;
using AIToolbox.Ductwork.Core.Drawings;
using AIToolbox.Ductwork.Core.Reports;
using ClosedXML.Excel;

namespace AIToolbox.Ductwork.Tests;

/// <summary>Marked areas on a sheet: left-out, count-only and subtotal areas, and which items count as inside one.</summary>
public class AreaTests
{
    private static long _id = 5000;
    private static readonly Guid SheetA = Guid.NewGuid();
    private static readonly Guid SheetB = Guid.NewGuid();

    private static BuildingTypeRecord Type(string name, int multiplier) => new()
    {
        BuildingTypeId = Interlocked.Increment(ref _id), Name = name, Kind = BuildingKind.UnitType, Multiplier = multiplier,
        MultiplierSource = MultiplierSource.Manual, Confirmed = true, JobId = 1, CreatedBy = "t"
    };

    private static EntityRecord Item(BuildingTypeRecord type, Guid? sheet, BoundingBox? box, string kind = "Boot", decimal qty = 1, QuantityUnit unit = QuantityUnit.EA,
        Disposition disposition = Disposition.Included, string? path = null, string? sheetRef = null) => new()
    {
        EntityId = Interlocked.Increment(ref _id), JobId = 1, BuildingTypeId = type.BuildingTypeId, DetectionId = "d" + _id, Type = kind, Size = "4x10x7", Quantity = qty, Unit = unit,
        Disposition = disposition, ReviewStatus = ReviewStatus.Verified, Method = DetectionMethod.Text, Family = DetectorFamily.LabelFlagCount,
        SheetId = sheet, Box = box, PathJson = path, SheetViewRef = sheetRef
    };

    private static AreaMark Area(RegionKind kind, Guid sheet, double x0, double y0, double x1, double y1, string? label = null, string? reason = null, string? sheetNumber = "M1.6", int page = 6) =>
        new(Guid.NewGuid(), kind, label, reason, sheet, page, sheetNumber, "MECHANICAL PLAN", [[x0, y0], [x1, y0], [x1, y1], [x0, y1]]);

    private static BoundingBox Box(double x0, double y0, double x1, double y1) => new(x0, y0, x1, y1);

    private static CountSheet Sheet(IReadOnlyList<BuildingTypeRecord> types, IReadOnlyList<EntityRecord> items, params AreaMark[] areas) =>
        CountSheetBuilder.Build(1, types, items, new CountContext(new Dictionary<long, JobProductRecord>(), CountSettings.Standard) { Areas = areas });

    private static decimal? JobTotal(CountSheet s) => s.Totals.Single(t => t.Type == "Boot").Total;

    // ---- who is inside

    [Fact]
    public void An_item_is_inside_only_when_its_whole_box_is_inside_the_area()
    {
        var t = Type("Type 4", 1);
        var area = Area(RegionKind.Subtotal, SheetA, 0, 0, 100, 100, "Kitchen");
        Assert.True(AreaGeometry.IsInside(Item(t, SheetA, Box(10, 10, 20, 20)), area));
        Assert.False(AreaGeometry.IsInside(Item(t, SheetA, Box(90, 90, 110, 110)), area));   // overlaps the edge
        Assert.False(AreaGeometry.IsInside(Item(t, SheetA, Box(200, 200, 210, 210)), area));  // outside
        Assert.False(AreaGeometry.IsInside(Item(t, SheetB, Box(10, 10, 20, 20)), area));      // right place, wrong sheet
        Assert.False(AreaGeometry.IsInside(Item(t, SheetA, null), area));                      // no box: nothing to place
    }

    [Fact]
    public void A_run_is_inside_when_the_point_halfway_along_it_is_whatever_its_ends_do()
    {
        var t = Type("Type 4", 1);
        var area = Area(RegionKind.Subtotal, SheetA, 40, -10, 60, 10, "Kitchen");
        var through = Item(t, SheetA, Box(0, 0, 100, 0), "Flex duct", 100, QuantityUnit.LF, path: "[[0,0],[100,0]]");           // both ends outside, middle (50,0) inside
        var endsIn = Item(t, SheetA, Box(45, 0, 300, 0), "Flex duct", 100, QuantityUnit.LF, path: "[[45,0],[55,0],[300,0]]");   // starts inside, middle far outside
        Assert.True(AreaGeometry.IsInside(through, area));
        Assert.False(AreaGeometry.IsInside(endsIn, area));
        Assert.Equal((50d, 0d), AreaGeometry.Midpoint([[0, 0], [100, 0]]));
        Assert.Equal((10d, 15d), AreaGeometry.Midpoint([[0, 0], [10, 0], [10, 40]]));   // 50 long, so halfway is 25 along: 10 across, 15 up
    }

    [Fact]
    public void An_item_with_no_sheet_id_is_placed_by_its_sheet_reference_the_way_the_browser_does()
    {
        var t = Type("Type 4", 1);
        var area = Area(RegionKind.Subtotal, SheetA, 0, 0, 100, 100, "Kitchen", sheetNumber: "M1.6");
        Assert.True(AreaGeometry.IsInside(Item(t, null, Box(10, 10, 20, 20), sheetRef: " m1.6 "), area));
        Assert.True(AreaGeometry.IsInside(Item(t, null, Box(10, 10, 20, 20), sheetRef: "P6"), area));
        Assert.False(AreaGeometry.IsInside(Item(t, null, Box(10, 10, 20, 20), sheetRef: "M2.1"), area));
    }

    // ---- left out

    [Fact]
    public void An_item_inside_a_left_out_area_is_not_counted_and_counts_again_without_the_area()
    {
        var t = Type("Type 4", 26);
        var inside = Item(t, SheetA, Box(10, 10, 20, 20));
        var outside = Item(t, SheetA, Box(300, 300, 310, 310));
        var legend = Area(RegionKind.Exclude, SheetA, 0, 0, 100, 100, reason: "Legend, not part of the plan");

        var with = Sheet([t], [inside, outside], legend);
        Assert.Equal(26m, JobTotal(with));                                           // only the outside item, times 26
        var line = with.Blocks.Single().Lines.Single(l => l.Disposition == Disposition.Excluded);
        Assert.Equal((1, ExtendedState.NotCounted), (line.EntityCount, line.State));  // listed, not counted, so nothing quietly disappears
        var note = Assert.Single(with.AreaNotes);
        Assert.Equal((RegionKind.Exclude, 1), (note.Kind, note.Items));

        Assert.Equal(52m, JobTotal(Sheet([t], [inside, outside])));                   // remove the area and both count: nothing about the item changed
    }

    [Fact]
    public void A_left_out_area_does_not_touch_items_that_are_already_undecided_or_furnished_by_someone_else()
    {
        var t = Type("Type 4", 1);
        var tbd = Item(t, SheetA, Box(10, 10, 20, 20), disposition: Disposition.TBD);
        var furnished = Item(t, SheetA, Box(30, 30, 40, 40), disposition: Disposition.FactoryFurnished);
        var s = Sheet([t], [tbd, furnished], Area(RegionKind.Exclude, SheetA, 0, 0, 100, 100, reason: "x"));
        Assert.Equal([Disposition.FactoryFurnished, Disposition.TBD], s.Blocks.Single().Lines.Select(l => l.Disposition).Order());
        Assert.Equal(0, Assert.Single(s.AreaNotes).Items);
    }

    // ---- count only

    [Fact]
    public void A_count_only_area_counts_what_is_inside_it_on_that_sheet_and_leaves_the_rest_of_that_sheet_out()
    {
        var t = Type("Type 4", 1);
        var inside = Item(t, SheetA, Box(10, 10, 20, 20));
        var outsideSameSheet = Item(t, SheetA, Box(300, 300, 310, 310));
        var otherSheet = Item(t, SheetB, Box(300, 300, 310, 310));
        var s = Sheet([t], [inside, outsideSameSheet, otherSheet], Area(RegionKind.Include, SheetA, 0, 0, 100, 100));

        Assert.Equal(2m, JobTotal(s));                       // the one inside, and the one on another sheet (no count-only area there)
        Assert.Equal(1, Assert.Single(s.AreaNotes).Items);   // one item outside it was left out
    }

    [Fact]
    public void Leaving_an_area_out_wins_over_a_count_only_area()
    {
        var t = Type("Type 4", 1);
        var item = Item(t, SheetA, Box(10, 10, 20, 20));
        var s = Sheet([t], [item], Area(RegionKind.Include, SheetA, 0, 0, 100, 100), Area(RegionKind.Exclude, SheetA, 0, 0, 50, 50, reason: "Stair"));
        Assert.Empty(s.Totals);
    }

    // ---- subtotal

    [Fact]
    public void A_subtotal_area_has_the_same_lines_multiplied_out_by_building_type_and_its_items_stay_in_the_job_totals()
    {
        var t4 = Type("Type 4", 26);
        var items = new List<EntityRecord>();
        for (var i = 0; i < 3; i++) items.Add(Item(t4, SheetA, Box(10 + i * 10, 10, 15 + i * 10, 15)));       // three in the kitchen
        for (var i = 0; i < 2; i++) items.Add(Item(t4, SheetA, Box(300 + i * 10, 300, 305 + i * 10, 305)));   // two elsewhere
        var s = Sheet([t4], items, Area(RegionKind.Subtotal, SheetA, 0, 0, 100, 100, "Kitchen"));

        Assert.Equal(130m, JobTotal(s));                                         // all five, times 26, exactly as without the area
        var kitchen = Assert.Single(s.AreaSubtotals);
        Assert.Equal(("Kitchen", "M1.6"), (kitchen.Label, kitchen.SheetLabel));
        var line = Assert.Single(kitchen.Totals);
        Assert.Equal((78m, "Boot", true), (line.Total, line.Type, line.IsComplete));   // three, times 26
        Assert.Equal(3, Assert.Single(s.AreaNotes).Items);
    }

    [Fact]
    public void A_subtotal_with_an_unconfirmed_multiplier_is_to_be_determined_like_any_other_line()
    {
        var unsure = new BuildingTypeRecord
        {
            BuildingTypeId = Interlocked.Increment(ref _id), Name = "Type 9", Kind = BuildingKind.UnitType, Multiplier = 5, MultiplierSource = MultiplierSource.Suggested, Confirmed = false, JobId = 1, CreatedBy = "t"
        };
        var s = Sheet([unsure], [Item(unsure, SheetA, Box(10, 10, 20, 20))], Area(RegionKind.Subtotal, SheetA, 0, 0, 100, 100, "Kitchen"));
        var line = Assert.Single(Assert.Single(s.AreaSubtotals).Totals);
        Assert.Null(line.Total);
        Assert.False(line.IsComplete);
    }

    [Fact]
    public void An_area_with_nothing_inside_still_shows_as_an_empty_subtotal()
    {
        var t = Type("Type 4", 1);
        var s = Sheet([t], [Item(t, SheetA, Box(300, 300, 310, 310))], Area(RegionKind.Subtotal, SheetA, 0, 0, 100, 100, "Kitchen"));
        Assert.Empty(Assert.Single(s.AreaSubtotals).Totals);
    }

    [Fact]
    public void A_traced_run_counts_in_the_subtotal_by_its_midpoint_with_its_length()
    {
        var t = Type("Type 4", 2);
        var run = Item(t, SheetA, Box(0, 0, 100, 0), "Flex duct", 40, QuantityUnit.LF, path: "[[0,0],[100,0]]");
        var s = Sheet([t], [run], Area(RegionKind.Subtotal, SheetA, 40, -10, 60, 10, "Duct room"));
        var line = Assert.Single(Assert.Single(s.AreaSubtotals).Totals);
        Assert.Equal((80m, QuantityUnit.LF), (line.Total, line.Unit));
    }

    [Fact]
    public void Items_left_out_by_an_area_are_also_left_out_of_a_subtotal_that_contains_them()
    {
        var t = Type("Type 4", 1);
        var item = Item(t, SheetA, Box(10, 10, 20, 20));
        var s = Sheet([t], [item], Area(RegionKind.Subtotal, SheetA, 0, 0, 100, 100, "Kitchen"), Area(RegionKind.Exclude, SheetA, 0, 0, 50, 50, reason: "Stair"));
        Assert.Empty(Assert.Single(s.AreaSubtotals).Totals);
        Assert.Empty(s.Totals);
    }

    // ---- the reports show the same lines under the area's name

    [Fact]
    public void Every_report_format_shows_a_subtotal_area_as_a_named_band_with_the_normal_lines_under_it()
    {
        var t4 = Type("Type 4", 26);
        var items = Enumerable.Range(0, 3).Select(i => Item(t4, SheetA, Box(10 + i * 10, 10, 15 + i * 10, 15))).Append(Item(t4, SheetA, Box(300, 300, 305, 305))).ToList();
        var sheet = Sheet([t4], items, Area(RegionKind.Subtotal, SheetA, 0, 0, 100, 100, "Kitchen"), Area(RegionKind.Exclude, SheetA, 400, 400, 500, 500, reason: "Legend"));
        var model = new ReportModel
        {
            Job = new ReportJob(1, "Willowood", null, null, null, "o@example.com", "Active", 0, null, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            Sheet = sheet, Rules = [], Details = [], Metrics = new ReportMetrics(0, 0, 0, new Dictionary<string, double>())
        };
        var stamp = new ReportStamp("someone@example.com", new DateTime(2026, 10, 19, 12, 0, 0, DateTimeKind.Utc), IsIssued: false);

        using (var book = new XLWorkbook(new MemoryStream(new ExcelReportRenderer().Render(model, stamp))))
        {
            var totals = book.Worksheet("Job totals");
            var rows = totals.RowsUsed().ToList();
            var band = rows.Single(r => r.Cell(1).GetString().StartsWith("Subtotal area: Kitchen (sheet M1.6)"));
            var main = rows.Single(r => r.Cell(3).GetString() == "Boot" && r.RowNumber() < band.RowNumber());
            var under = totals.Row(band.RowNumber() + 1);
            Assert.Equal(104d, main.Cell(9).GetDouble());                              // four boots x 26, the area's items included
            Assert.Equal(("Boot", 78d), (under.Cell(3).GetString(), under.Cell(9).GetDouble()));   // the three in the kitchen x 26
            Assert.Contains(rows, r => r.Cell(1).GetString().StartsWith("Area left out of the count on sheet M1.6 (Legend)"));
        }

        var html = System.Text.Encoding.UTF8.GetString(new HtmlReportRenderer().Render(model, stamp));
        Assert.Contains("Subtotal area: Kitchen (sheet M1.6)", html);
        Assert.Contains("tr class=\"indent\"", html);
        Assert.Contains("Subtotal area &quot;Kitchen&quot; on sheet M1.6: 3 item(s) inside it.", html);

        Assert.True(new PdfReportRenderer().Render(model, stamp).Length > 1000);   // it draws without error
    }
}
