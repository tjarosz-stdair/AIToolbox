using AIToolbox.Ductwork.Contracts;
using AIToolbox.Ductwork.Core.Counting;
using AIToolbox.Ductwork.Core.Data;
using AIToolbox.Ductwork.Core.Jobs;
using AIToolbox.Ductwork.Core.Tasks;

namespace AIToolbox.Ductwork.Tests;

/// <summary>
/// Listing a job's items: a screen takes them a page at a time with a cursor, and everything that adds them up takes all of them. Nothing may stop
/// partway without saying so, because a short list looks like a small job and a short sum looks like a right answer.
/// </summary>
public class EntityPagingTests(SqlFixture db) : IClassFixture<SqlFixture>
{
    private const string Owner = "owner@example.com";
    private const string Editor = "editor@example.com";

    private static AuditContext Ctx(string email) => AuditContext.ForUser(email, displayName: email.Split('@')[0], sessionId: "s-" + email, userAgent: "tests");

    /// <summary>A job with this many items reported by a worker, one in ten of them undecided so a filter has something to separate.</summary>
    private async Task<long> JobWithItemsAsync(int count)
    {
        var jobs = new JobRepository(db.ConnectionString);
        var job = await jobs.CreateAsync(new NewJob { Name = "Paging " + Guid.NewGuid().ToString("N")[..8] }, Ctx(Owner));
        await jobs.AddMemberAsync(job.JobId, Editor, JobRole.Editor, Ctx(Owner));
        var token = (await new EditLockService(db.ConnectionString).AcquireAsync(job.JobId, Ctx(Editor))).Token!;
        await using var connection = await db.OpenAsync();
        var producerRef = ProducerRef.Algorithm("paging", "0.1.0", "h");
        var producer = await ProducerStore.EnsureProducerAsync(connection, producerRef);
        var tasks = new ProcessingTaskRepository(db.ConnectionString);
        var type = "t-" + Guid.NewGuid().ToString("N")[..10];
        var queued = await tasks.EnqueueAsync(new NewProcessingTask { JobId = job.JobId, TaskType = type, ProducerId = producer }, token, Ctx(Editor));
        var claimed = (await tasks.ClaimNextAsync(AuditContext.ForWorker("w"), [type]))!;
        Assert.Equal(queued.ProcessingTaskId, claimed.ProcessingTaskId);

        var detections = Enumerable.Range(0, count).Select(i => new DetectionProposal
        {
            DetectionId = "d" + i, Type = "Boot", Size = "4x10x7", BuildingType = "Type 4", Quantity = 1, Confidence = 0.95, Method = DetectionMethod.Text,
            Family = DetectorFamily.LabelFlagCount, Disposition = i % 10 == 0 ? Disposition.TBD : null, Box = new BoundingBox(1, 2, 3, 4), SheetViewRef = "M1.2", Evidence = "label"
        }).ToList();
        await new TaskResultIngestor(db.ConnectionString).SubmitAsync(claimed.ProcessingTaskId, AuditContext.ForWorker("w"), new TaskResultManifest
        {
            ContractVersion = ContractInfo.Version, TaskType = type, TaskPublicId = claimed.PublicId.ToString("D"), Producer = producerRef, Detections = detections, Findings = []
        }, null);
        return job.JobId;
    }

    [Fact]
    public async Task With_no_limit_everything_is_returned_and_the_count_sheet_adds_up_all_of_it()
    {
        var job = await JobWithItemsAsync(1500);
        var items = new EntityRepository(db.ConnectionString);

        var all = await items.ListByJobAsync(job);
        var sheet = await new CountSheetRepository(db.ConnectionString).BuildAsync(job);

        Assert.Equal(1500, all.Count);
        Assert.Equal(1500, sheet.Blocks.SelectMany(b => b.Lines).Sum(l => l.EntityCount));       // not 1,000 and not 5,000: all of them
        Assert.Equal(100, (await items.ListByJobAsync(job, new EntityFilter { Limit = 100 })).Count);
    }

    [Fact]
    public async Task Pages_chain_by_cursor_through_every_item_once_in_id_order()
    {
        var job = await JobWithItemsAsync(1003);
        var items = new EntityRepository(db.ConnectionString);
        var seen = new List<long>();
        long? after = null;
        var pages = 0;

        for (;;)
        {
            var page = await items.ListByJobAsync(job, new EntityFilter { Limit = 400, AfterEntityId = after });
            if (page.Count == 0) break;
            pages++;
            seen.AddRange(page.Select(e => e.EntityId));
            after = page[^1].EntityId;
        }

        Assert.Equal(3, pages);                                                                  // 400 + 400 + 203
        Assert.Equal(1003, seen.Count);
        Assert.Equal(seen.Order().ToList(), seen);
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    [Fact]
    public async Task The_total_follows_the_filter_and_ignores_the_page()
    {
        var job = await JobWithItemsAsync(100);
        var items = new EntityRepository(db.ConnectionString);

        Assert.Equal(100, await items.CountByJobAsync(job));
        Assert.Equal(10, await items.CountByJobAsync(job, new EntityFilter { Disposition = Disposition.TBD, Limit = 3, AfterEntityId = 5 }));   // the page does not change what "in all" means
        Assert.Equal(10, (await items.ListByJobAsync(job, new EntityFilter { Disposition = Disposition.TBD })).Count);
    }
}
