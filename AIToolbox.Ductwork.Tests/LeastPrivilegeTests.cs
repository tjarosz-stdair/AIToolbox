using AIToolbox.Ductwork.Contracts;
using AIToolbox.Ductwork.Core.Archive;
using AIToolbox.Ductwork.Core.Counting;
using AIToolbox.Ductwork.Core.Data;
using AIToolbox.Ductwork.Core.Drawings;
using AIToolbox.Ductwork.Core.Jobs;
using AIToolbox.Ductwork.Core.Progress;
using AIToolbox.Ductwork.Core.Status;
using AIToolbox.Ductwork.Core.Tasks;
using Microsoft.Data.SqlClient;

namespace AIToolbox.Ductwork.Tests;

/// <summary>
/// The app is deployed with a database login that is not the owner of the schema. Every other test runs as the owner, which can do anything, so a
/// missing permission would pass them all and break the site. This runs the work the app does under a user that holds exactly the grants the
/// runbook tells an administrator to give, and so keeps that list honest. (Restoring an archive needs ALTER: it bulk-copies rows back with their
/// original ids and checks constraints, and the database insists on ALTER for that.)
/// </summary>
public sealed class LeastPrivilegeTests(SqlFixture db) : IClassFixture<SqlFixture>, IDisposable
{
    /// <summary>What the runbook says to grant. Change one and change the other.</summary>
    public const string Grants = "SELECT, INSERT, UPDATE, DELETE, ALTER ON SCHEMA::ductwork";

    private const string User = "ductwork_app_test";
    private const string Owner = "owner@example.com";
    private const string Editor = "editor@example.com";

    private readonly string _drawings = Path.Combine(Path.GetTempPath(), "ductwork-lp-d-" + Guid.NewGuid().ToString("N"));
    private readonly string _archives = Path.Combine(Path.GetTempPath(), "ductwork-lp-a-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        foreach (var dir in new[] { _drawings, _archives })
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
    }

    private static readonly SemaphoreSlim UserLock = new(1, 1);
    private static bool _userMade;

    /// <summary>
    /// Connections that act as the restricted user. Pooling is off because a pooled connection that was impersonating cannot be reset and
    /// comes back broken; this is only about the test, not the app.
    /// </summary>
    private Func<CancellationToken, Task<SqlConnection>> Restricted => async ct =>
    {
        await UserLock.WaitAsync(ct);
        try
        {
            if (!_userMade)
            {
                await db.ExecAsync($"IF USER_ID('{User}') IS NULL CREATE USER {User} WITHOUT LOGIN; GRANT {Grants} TO {User};");
                _userMade = true;
            }
        }
        finally { UserLock.Release(); }

        var connection = new SqlConnection(new SqlConnectionStringBuilder(db.ConnectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"EXECUTE AS USER = '{User}';";
        await command.ExecuteNonQueryAsync(ct);
        return connection;
    };

    private static AuditContext Ctx(string email) => AuditContext.ForUser(email, displayName: email.Split('@')[0], sessionId: "s-" + email, userAgent: "tests");
    private static readonly AuditContext Runner = AuditContext.ForSystem("test runner");

    [Fact]
    public async Task The_user_the_runbook_describes_cannot_do_more_than_it_was_given()
    {
        await using var c = await Restricted(default);

        // Sanity check on the test itself: this really is a restricted user, so passing below means something. It cannot make a schema of its own.
        await using var other = c.CreateCommand();
        other.CommandText = "CREATE SCHEMA not_allowed;";
        await Assert.ThrowsAsync<SqlException>(() => other.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task Everyday_work_runs_under_the_grants_the_runbook_gives()
    {
        var jobs = new JobRepository(Restricted);
        var job = await jobs.CreateAsync(new NewJob { Name = "Least privilege " + Guid.NewGuid().ToString("N")[..8] }, Ctx(Owner));
        await jobs.AddMemberAsync(job.JobId, Editor, JobRole.Editor, Ctx(Owner));
        var locks = new EditLockService(Restricted, new LockSettings());
        var token = (await locks.AcquireAsync(job.JobId, Ctx(Editor))).Token!;

        await using var owner = await db.OpenAsync();
        var producerRef = ProducerRef.Algorithm("least-privilege", "0.1.0", "h");
        var producer = await ProducerStore.EnsureProducerAsync(owner, producerRef);
        var tasks = new ProcessingTaskRepository(Restricted, new TaskSettings());
        var type = "lp-" + Guid.NewGuid().ToString("N")[..8];
        var queued = await tasks.EnqueueAsync(new NewProcessingTask { JobId = job.JobId, TaskType = type, ProducerId = producer }, token, Ctx(Editor));
        var claimed = (await tasks.ClaimNextAsync(AuditContext.ForWorker("lp-worker"), [type]))!;
        Assert.Equal(queued.ProcessingTaskId, claimed.ProcessingTaskId);
        await tasks.HeartbeatAsync(claimed.ProcessingTaskId, "lp-worker", 1, 2, "half way");

        var detections = Enumerable.Range(0, 5).Select(i => new DetectionProposal
        {
            DetectionId = "d" + i, Type = "Boot", Size = "4x10x7", BuildingType = "Type 4", Quantity = 1, Confidence = 0.95, Method = DetectionMethod.Text,
            Family = DetectorFamily.LabelFlagCount, Box = new BoundingBox(1, 2, 3, 4), SheetViewRef = "M1.2", Evidence = "label"
        }).ToList();
        var result = await new TaskResultIngestor(Restricted).SubmitAsync(claimed.ProcessingTaskId, AuditContext.ForWorker("lp-worker"), new TaskResultManifest
        {
            ContractVersion = ContractInfo.Version, TaskType = type, TaskPublicId = claimed.PublicId.ToString("D"), Producer = producerRef, Detections = detections, Findings = []
        }, null);
        Assert.NotNull(result);

        Assert.Equal(5, (await new EntityRepository(Restricted).ListByJobAsync(job.JobId)).Count);
        Assert.Equal(5, (await new CountSheetRepository(Restricted).BuildAsync(job.JobId)).Blocks.SelectMany(b => b.Lines).Sum(l => l.EntityCount));

        // The duct-run slices: the job's product list, mapping items to a product, and an item's pack choices, all as the restricted user (an owner-context test cannot see a missing grant).
        var products = new JobProductRepository(Restricted);
        var product = await products.CreateAsync(job.JobId, new NewJobProduct { Name = "Least privilege box", PackQuantity = 5, PackUnit = QuantityUnit.EA }, token, Ctx(Editor));
        var review = new EntityReviewRepository(Restricted);
        var items = await new EntityRepository(Restricted).ListByJobAsync(job.JobId);
        Assert.Equal(2, await review.SetProductManyAsync(job.JobId, items.Take(2).Select(i => i.EntityId).ToList(), product.ProductId, token, Ctx(Editor)));
        var chosen = await review.EditAsync(items[0].EntityId, new EntityEdit { PacksOverride = 3, PackFlagAck = "orange:3" }, (await review.GetAsync(items[0].EntityId))!.Revision, null, token, Ctx(Editor));
        Assert.Equal((3, "orange:3", product.ProductId), (chosen.PacksOverride, chosen.PackFlagAck, chosen.JobProductId));
        Assert.Equal(2, (await products.GetAsync(product.ProductId))!.ItemCount);
        var countSettings = new CountSettingsRepository(Restricted);
        await countSettings.SetDefaultsAsync(job.JobId, 10, 20, token, Ctx(Editor));
        await countSettings.SetLineWasteAsync(job.JobId, "|||boot|4x10x7||||ea|" + product.ProductId, 5, token, Ctx(Editor));
        Assert.Equal(5m, (await countSettings.GetAsync(job.JobId)).LineWastePercent.Values.Single());
        Assert.Equal(10m, (await new CountSheetRepository(Restricted).BuildAsync(job.JobId)).Settings.DefaultWastePercent);
        var runLayers = new RunLayerRepository(Restricted);
        var layer = await runLayers.CreateAsync(job.JobId, "Flex duct 7in", null, token, Ctx(Editor));
        Assert.Equal(layer.RunLayerId, Assert.Single(await runLayers.ListByJobAsync(job.JobId)).RunLayerId);
        Assert.True(await runLayers.DeleteAsync(layer.RunLayerId, token, Ctx(Editor)));

        // What the status page and the live progress read.
        var status = new StatusRepository(Restricted);
        Assert.Contains((await status.GetActivityAsync()).OpenJobs, j => j.JobId == job.JobId);
        Assert.True((await status.GetStatsAsync()).TotalJobs >= 1);
        Assert.True((await status.GetFactsAsync()).AppliedVersions.Count >= 15);
        var tracker = new JobProgressTracker(Restricted, new NullSink());
        tracker.Watch(job.JobId);
        await tracker.PollOnceAsync();

        // Closing, archiving with the detail purged, and restoring it again: the one path that needs more than reading and writing rows.
        await locks.ReleaseAsync(token, Ctx(Editor));
        await jobs.CloseAsync(job.JobId, "Least-privilege test.", Ctx(Owner));
        var service = new ArchiveService(Restricted, new FileSystemArtifactStore(_drawings), new FileSystemArchiveStore(_archives), new ArchiveSettings { PurgeBatchRows = 3 });
        var before = await Fingerprint(job.JobId);
        var archive = await service.RequestArchiveAsync(job.JobId, ArchiveKind.Purge, job.Name, Ctx(Owner));
        Assert.True(await service.RunOperationAsync(archive.OperationId, "test", Runner));
        Assert.Equal(ArchiveOperationStatus.Succeeded, (await service.GetOperationAsync(archive.OperationId))!.Status);
        Assert.Equal(0, await db.ScalarAsync<int>("SELECT COUNT(*) FROM ductwork.Entity WHERE JobId = @j;", ("@j", job.JobId)));

        var restore = await service.RequestRestoreAsync(job.JobId, Ctx(Owner));
        Assert.True(await service.RunOperationAsync(restore.OperationId, "test", Runner));
        var op = await service.GetOperationAsync(restore.OperationId);
        Assert.True(op!.Status == ArchiveOperationStatus.Succeeded, $"The restore did not finish under the documented grants: {op.Status} {op.Error} {op.Message}");
        Assert.Equal(before, await Fingerprint(job.JobId));
    }

    private async Task<string> Fingerprint(long jobId)
    {
        await using var c = await db.OpenAsync();
        return (await ArchiveFingerprint.OfAsync(c, jobId)).Hash;
    }

    private sealed class NullSink : IJobProgressSink
    {
        public Task SendAsync(long jobId, IReadOnlyList<JobProgressEvent> events, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
