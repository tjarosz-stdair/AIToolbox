using AIToolbox.Ductwork.Contracts;
using AIToolbox.Ductwork.Core.Counting;
using AIToolbox.Ductwork.Core.Jobs;
using Microsoft.Data.SqlClient;

namespace AIToolbox.Ductwork.Tests;

public sealed class JobProductTests(SqlFixture db) : IClassFixture<SqlFixture>
{
    private const string Owner = "owner@example.com";
    private const string Editor = "editor@example.com";
    private const string Viewer = "viewer@example.com";

    private Func<CancellationToken, Task<SqlConnection>> Open => async ct =>
    {
        var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
    };

    private JobProductRepository Products => new(Open);
    private EntityReviewRepository Review => new(Open);

    private static AuditContext Ctx(string email) => AuditContext.ForUser(email, displayName: email.Split('@')[0], sessionId: "s-" + email, userAgent: "tests");

    private sealed record Setup(JobRecord Job, EditToken Token);

    private async Task<Setup> JobAsync()
    {
        var jobs = new JobRepository(db.ConnectionString);
        var job = await jobs.CreateAsync(new NewJob { Name = "Products " + Guid.NewGuid().ToString("N")[..8] }, Ctx(Owner));
        await jobs.AddMemberAsync(job.JobId, Editor, JobRole.Editor, Ctx(Owner));
        await jobs.AddMemberAsync(job.JobId, Viewer, JobRole.Viewer, Ctx(Owner));
        return new Setup(job, (await new EditLockService(db.ConnectionString).AcquireAsync(job.JobId, Ctx(Editor))).Token!);
    }

    private static NewJobProduct Bag(string name = "7 in flex duct, 25 ft bag", decimal pack = 25, QuantityUnit unit = QuantityUnit.LF) => new() { Name = name, PackQuantity = pack, PackUnit = unit, ItemCode = "FD7-25" };

    private Task<EntityRecord> ItemAsync(Setup s, QuantityUnit unit = QuantityUnit.LF, string type = "Flex duct") =>
        Review.AddAsync(s.Job.JobId, new NewManualEntity { Type = type, Quantity = 10, Unit = unit }, s.Token, Ctx(Editor));

    [Fact]
    public async Task A_job_keeps_its_own_product_list_with_unique_names_real_pack_sizes_and_an_audit_trail()
    {
        var s = await JobAsync();
        var bag = await Products.CreateAsync(s.Job.JobId, Bag(), s.Token, Ctx(Editor));
        Assert.Equal(("7 in flex duct, 25 ft bag", 25m, QuantityUnit.LF, ProductSource.Manual, true, 1, 0), (bag.Name, bag.PackQuantity, bag.PackUnit, bag.Source, bag.IsActive, bag.Revision, bag.ItemCount));
        Assert.Equal("FD7-25", bag.ItemCode);

        // Names are unique within a job ignoring case and spacing, and a pack must hold something real.
        var duplicate = await Assert.ThrowsAsync<JobRuleViolationException>(() => Products.CreateAsync(s.Job.JobId, Bag("  7 IN  flex duct,   25 ft BAG "), s.Token, Ctx(Editor)));
        Assert.Contains("already has a product", duplicate.Message);
        await Assert.ThrowsAsync<JobRuleViolationException>(() => Products.CreateAsync(s.Job.JobId, Bag("Zero", 0), s.Token, Ctx(Editor)));
        await Assert.ThrowsAsync<JobRuleViolationException>(() => Products.CreateAsync(s.Job.JobId, Bag("Negative", -5), s.Token, Ctx(Editor)));
        await Assert.ThrowsAsync<JobRuleViolationException>(() => Products.CreateAsync(s.Job.JobId, Bag("   "), s.Token, Ctx(Editor)));
        await Assert.ThrowsAsync<JobRuleViolationException>(() => Products.CreateAsync(s.Job.JobId, Bag("From the ERP") with { Source = ProductSource.P21, ItemCode = null }, s.Token, Ctx(Editor)));

        // The same name in another job is a different product.
        var other = await JobAsync();
        Assert.NotEqual(bag.ProductId, (await Products.CreateAsync(other.Job.JobId, Bag(), other.Token, Ctx(Editor))).ProductId);
        Assert.Single(await Products.ListByJobAsync(s.Job.JobId));

        // A person who can only look cannot change the list.
        await Assert.ThrowsAnyAsync<Exception>(() => Products.CreateAsync(s.Job.JobId, Bag("Viewer's"), s.Token, Ctx(Viewer)));

        // Edits say which revision they were made against, are audited, and switching a product off keeps it for the items that already use it.
        var renamed = await Products.UpdateAsync(bag.ProductId, new JobProductEdit { Name = "7in flex 25ft", PackQuantity = 50 }, bag.Revision, s.Token, Ctx(Editor));
        Assert.Equal(("7in flex 25ft", 50m, 2), (renamed.Name, renamed.PackQuantity, renamed.Revision));
        await Assert.ThrowsAsync<EntityConflictException>(() => Products.UpdateAsync(bag.ProductId, new JobProductEdit { Name = "stale" }, bag.Revision, s.Token, Ctx(Editor)));
        Assert.True((await new JobRepository(db.ConnectionString).VerifyAuditChainAsync(s.Job.JobId)).IsValid);
    }

    [Fact]
    public async Task An_item_is_mapped_to_a_product_sold_in_its_own_unit_and_the_mapping_can_be_undone()
    {
        var s = await JobAsync();
        var bag = await Products.CreateAsync(s.Job.JobId, Bag(), s.Token, Ctx(Editor));
        var run = await ItemAsync(s);

        var mapped = await Review.EditAsync(run.EntityId, new EntityEdit { JobProductId = bag.ProductId }, run.Revision, null, s.Token, Ctx(Editor));
        Assert.Equal((bag.ProductId, run.Revision + 1), (mapped.JobProductId, mapped.Revision));
        Assert.Equal(1, (await Products.GetAsync(bag.ProductId))!.ItemCount);

        // A box counted each cannot be bought by the foot.
        var boot = await ItemAsync(s, QuantityUnit.EA, "Boot");
        var wrongUnit = await Assert.ThrowsAsync<JobRuleViolationException>(() => Review.EditAsync(boot.EntityId, new EntityEdit { JobProductId = bag.ProductId }, boot.Revision, null, s.Token, Ctx(Editor)));
        Assert.Contains("sold in LF", wrongUnit.Message);
        // Changing the item's unit under its product is refused for the same reason.
        await Assert.ThrowsAsync<JobRuleViolationException>(() => Review.EditAsync(run.EntityId, new EntityEdit { Unit = QuantityUnit.EA }, mapped.Revision, null, s.Token, Ctx(Editor)));

        // A product of another job is not a product here, and a switched-off one cannot be newly chosen.
        var other = await JobAsync();
        var foreign = await Products.CreateAsync(other.Job.JobId, Bag("Foreign"), other.Token, Ctx(Editor));
        await Assert.ThrowsAsync<JobRuleViolationException>(() => Review.EditAsync(run.EntityId, new EntityEdit { JobProductId = foreign.ProductId }, mapped.Revision, null, s.Token, Ctx(Editor)));
        var off = await Products.CreateAsync(s.Job.JobId, Bag("Retired bag"), s.Token, Ctx(Editor));
        await Products.UpdateAsync(off.ProductId, new JobProductEdit { IsActive = false }, off.Revision, s.Token, Ctx(Editor));
        var second = await ItemAsync(s);
        var retired = await Assert.ThrowsAsync<JobRuleViolationException>(() => Review.EditAsync(second.EntityId, new EntityEdit { JobProductId = off.ProductId }, second.Revision, null, s.Token, Ctx(Editor)));
        Assert.Contains("switched off", retired.Message);

        // A product's unit cannot change while items use it.
        var current = (await Products.GetAsync(bag.ProductId))!;
        await Assert.ThrowsAsync<JobRuleViolationException>(() => Products.UpdateAsync(bag.ProductId, new JobProductEdit { PackUnit = QuantityUnit.EA }, current.Revision, s.Token, Ctx(Editor)));

        // The mapping is an ordinary revision: undo takes it back, and so does clearing it.
        var undone = await Review.UndoAsync(run.EntityId, s.Token, Ctx(Editor));
        Assert.Null(undone.JobProductId);
        var again = await Review.EditAsync(run.EntityId, new EntityEdit { JobProductId = bag.ProductId }, undone.Revision, null, s.Token, Ctx(Editor));
        var cleared = await Review.EditAsync(run.EntityId, new EntityEdit { ClearJobProduct = true }, again.Revision, null, s.Token, Ctx(Editor));
        Assert.Null(cleared.JobProductId);
    }

    private CountSettingsRepository Settings => new(Open);

    [Fact]
    public async Task Waste_settings_are_saved_per_job_and_per_line_validated_audited_and_drive_the_count_sheet_without_changing_its_counts()
    {
        var s = await JobAsync();
        var bag = await Products.CreateAsync(s.Job.JobId, Bag(), s.Token, Ctx(Editor));
        var run = await ItemAsync(s);
        await Review.EditAsync(run.EntityId, new EntityEdit { Quantity = 128, JobProductId = bag.ProductId }, run.Revision, null, s.Token, Ctx(Editor));
        var sheets = new CountSheetRepository(Open);

        // Nothing set: no allowance, the standard 15% warning, and packs from the plain total (128 ft / 25 ft bags = 6).
        var plain = (await sheets.BuildAsync(s.Job.JobId)).Totals.Single();
        Assert.Equal((128m, 0m, true, 6, 128m), (plain.Total, plain.WastePercent, plain.WasteIsDefault, plain.Packs, plain.CountedWithAllowance));
        Assert.Equal(15m, (await sheets.BuildAsync(s.Job.JobId)).Settings.LeftoverFlagPercent);

        // A job default of 10%: 140.8 ft, still 6 bags. The count itself does not move.
        var defaults = await Settings.SetDefaultsAsync(s.Job.JobId, 10, 20, s.Token, Ctx(Editor));
        Assert.Equal((10m, 20m), (defaults.DefaultWastePercent, defaults.LeftoverFlagPercent));
        var withDefault = (await sheets.BuildAsync(s.Job.JobId)).Totals.Single();
        Assert.Equal((128m, 10m, true, 140.8m, 6), (withDefault.Total, withDefault.WastePercent, withDefault.WasteIsDefault, withDefault.CountedWithAllowance, withDefault.Packs));

        // This line gets its own 25%: 160 ft, 7 bags. Setting the same value again changes nothing; taking it off returns to the default.
        var line = await Settings.SetLineWasteAsync(s.Job.JobId, withDefault.LineKey, 25, s.Token, Ctx(Editor));
        Assert.Equal(25m, line.LineWastePercent[withDefault.LineKey]);
        await Settings.SetLineWasteAsync(s.Job.JobId, withDefault.LineKey, 25, s.Token, Ctx(Editor));
        var own = (await sheets.BuildAsync(s.Job.JobId)).Totals.Single();
        Assert.Equal((25m, false, 160m, 7), (own.WastePercent, own.WasteIsDefault, own.CountedWithAllowance, own.Packs));
        await Settings.SetLineWasteAsync(s.Job.JobId, withDefault.LineKey, 0, s.Token, Ctx(Editor));                      // an explicit zero is an allowance of its own
        Assert.Equal((0m, false), ((await sheets.BuildAsync(s.Job.JobId)).Totals.Single().WastePercent, (await sheets.BuildAsync(s.Job.JobId)).Totals.Single().WasteIsDefault));
        await Settings.SetLineWasteAsync(s.Job.JobId, withDefault.LineKey, null, s.Token, Ctx(Editor));
        var back = (await sheets.BuildAsync(s.Job.JobId)).Totals.Single();
        Assert.Equal((10m, true), (back.WastePercent, back.WasteIsDefault));

        // Settings are the job's own, bounded, and need the edit lock.
        await Assert.ThrowsAsync<JobRuleViolationException>(() => Settings.SetDefaultsAsync(s.Job.JobId, -1, null, s.Token, Ctx(Editor)));
        await Assert.ThrowsAsync<JobRuleViolationException>(() => Settings.SetDefaultsAsync(s.Job.JobId, 201, null, s.Token, Ctx(Editor)));
        await Assert.ThrowsAsync<JobRuleViolationException>(() => Settings.SetDefaultsAsync(s.Job.JobId, null, 101, s.Token, Ctx(Editor)));
        await Assert.ThrowsAsync<JobRuleViolationException>(() => Settings.SetLineWasteAsync(s.Job.JobId, "  ", 5, s.Token, Ctx(Editor)));
        await Assert.ThrowsAsync<JobRuleViolationException>(() => Settings.SetLineWasteAsync(s.Job.JobId, new string('k', 451), 5, s.Token, Ctx(Editor)));
        await Assert.ThrowsAnyAsync<Exception>(() => Settings.SetDefaultsAsync(s.Job.JobId, 5, null, s.Token, Ctx(Viewer)));
        Assert.Equal(10m, (await Settings.GetAsync(s.Job.JobId)).DefaultWastePercent);

        // Another job's settings are its own.
        var other = await JobAsync();
        Assert.Equal((0m, 15m), ((await Settings.GetAsync(other.Job.JobId)).DefaultWastePercent, (await Settings.GetAsync(other.Job.JobId)).LeftoverFlagPercent));
        Assert.True((await new JobRepository(db.ConnectionString).VerifyAuditChainAsync(s.Job.JobId)).IsValid);
    }

    [Fact]
    public async Task Many_items_are_mapped_at_once_each_with_its_own_revision_and_one_wrong_item_changes_nothing()
    {
        var s = await JobAsync();
        var bag = await Products.CreateAsync(s.Job.JobId, Bag(), s.Token, Ctx(Editor));
        var a = await ItemAsync(s);
        var b = await ItemAsync(s);
        var boot = await ItemAsync(s, QuantityUnit.EA, "Boot");

        // A boot in the list makes the whole request fail, and nothing is half done.
        await Assert.ThrowsAsync<JobRuleViolationException>(() => Review.SetProductManyAsync(s.Job.JobId, [a.EntityId, b.EntityId, boot.EntityId], bag.ProductId, s.Token, Ctx(Editor)));
        Assert.Null((await Review.GetAsync(a.EntityId))!.JobProductId);

        Assert.Equal(2, await Review.SetProductManyAsync(s.Job.JobId, [a.EntityId, b.EntityId], bag.ProductId, s.Token, Ctx(Editor)));
        Assert.Equal(0, await Review.SetProductManyAsync(s.Job.JobId, [a.EntityId, b.EntityId], bag.ProductId, s.Token, Ctx(Editor)));      // already there: nothing to do
        Assert.Equal(2, (await Products.GetAsync(bag.ProductId))!.ItemCount);
        Assert.Equal(a.Revision + 1, (await Review.GetAsync(a.EntityId))!.Revision);

        Assert.Equal(2, await Review.SetProductManyAsync(s.Job.JobId, [a.EntityId, b.EntityId], null, s.Token, Ctx(Editor)));
        Assert.All(new[] { a, b }, x => Assert.Null(Review.GetAsync(x.EntityId).Result!.JobProductId));
        await Assert.ThrowsAsync<JobRuleViolationException>(() => Review.SetProductManyAsync(s.Job.JobId, [], bag.ProductId, s.Token, Ctx(Editor)));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Review.SetProductManyAsync(s.Job.JobId, [long.MaxValue], bag.ProductId, s.Token, Ctx(Editor)));
        Assert.True((await new JobRepository(db.ConnectionString).VerifyAuditChainAsync(s.Job.JobId)).IsValid);
    }
}
