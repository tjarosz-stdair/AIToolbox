using AIToolbox.Ductwork.Contracts;
using AIToolbox.Ductwork.Core.Activity;
using AIToolbox.Ductwork.Core.Data;
using AIToolbox.Ductwork.Core.Drawings;
using AIToolbox.Ductwork.Core.Jobs;
using AIToolbox.Ductwork.Core.Status;
using AIToolbox.Ductwork.Core.Tasks;

namespace AIToolbox.Ductwork.Tests;

/// <summary>
/// What the administrator's status page reads. The test database is shared by every test, so what is asserted about totals is how much they
/// changed, and what is asserted about rows is the rows these tests made.
/// </summary>
public class StatusRepositoryTests(SqlFixture db) : IClassFixture<SqlFixture>
{
    private const string Owner = "owner@example.com";
    private const string Editor = "editor@example.com";

    private StatusRepository Status() => new(db.ConnectionString);

    private static AuditContext Ctx(string email) => AuditContext.ForUser(email, displayName: email.Split('@')[0], sessionId: "s-" + email, userAgent: "tests");

    private async Task<(JobRecord Job, EditToken Token)> NewJobAsync(string owner = Owner)
    {
        var jobs = new JobRepository(db.ConnectionString);
        var job = await jobs.CreateAsync(new NewJob { Name = "Status " + Guid.NewGuid().ToString("N")[..8] }, Ctx(owner));
        await jobs.AddMemberAsync(job.JobId, Editor, JobRole.Editor, Ctx(owner));
        return (job, (await new EditLockService(db.ConnectionString).AcquireAsync(job.JobId, Ctx(Editor))).Token!);
    }

    private async Task<ProcessingTaskRecord> QueueAsync(JobRecord job, EditToken token, string type)
    {
        await using var connection = await db.OpenAsync();
        var producer = await ProducerStore.EnsureProducerAsync(connection, ProducerRef.Algorithm("status-" + type, "0.1.0", "h"));
        return await new ProcessingTaskRepository(db.ConnectionString).EnqueueAsync(new NewProcessingTask { JobId = job.JobId, TaskType = type, ProducerId = producer }, token, Ctx(Editor));
    }

    [Fact]
    public async Task Activity_lists_waiting_and_running_work_with_the_job_its_owner_and_who_started_it()
    {
        var (job, token) = await NewJobAsync();
        var runningType = "run-" + Guid.NewGuid().ToString("N")[..8];
        var waitingType = "wait-" + Guid.NewGuid().ToString("N")[..8];
        var running = await QueueAsync(job, token, runningType);
        var waiting = await QueueAsync(job, token, waitingType);
        var tasks = new ProcessingTaskRepository(db.ConnectionString);
        await tasks.ClaimNextAsync(AuditContext.ForWorker("worker-1"), [runningType]);
        await tasks.HeartbeatAsync(running.ProcessingTaskId, "worker-1", 3, 10, "page 3 of 10");

        var report = await Status().GetActivityAsync();

        var run = report.ActiveTasks.Single(t => t.TaskId == running.ProcessingTaskId);
        Assert.Equal(("Running", job.Name, Owner, Editor, 3, 10, "page 3 of 10"), (run.Status, run.JobName, run.OwnerEmail, run.StartedBy, run.ProgressDone, run.ProgressTotal, run.ProgressMessage));
        Assert.Contains("worker-1", run.Worker);
        Assert.NotNull(run.StartedUtc);
        var wait = report.ActiveTasks.Single(t => t.TaskId == waiting.ProcessingTaskId);
        Assert.Equal("Queued", wait.Status);
        Assert.Null(wait.StartedUtc);
        Assert.True(report.TasksRunning >= 1 && report.TasksQueued >= 1);
        Assert.Equal(report.TasksRunning + report.TasksQueued, report.ActiveTasksTotal);
        Assert.True(report.OldestQueuedSeconds >= 0);
        Assert.True(report.JobsWithActiveTasks >= 1);

        var open = report.OpenJobs.Single(j => j.JobId == job.JobId);
        Assert.Equal((Owner, Owner, "Draft", 2, 2, Editor), (open.OwnerEmail, open.CreatedBy, open.State, open.Members, open.ActiveTasks, open.EditingBy));
    }

    [Fact]
    public async Task A_finished_task_and_a_completed_job_are_not_in_process()
    {
        var (job, token) = await NewJobAsync();
        var type = "done-" + Guid.NewGuid().ToString("N")[..8];
        var task = await QueueAsync(job, token, type);
        var tasks = new ProcessingTaskRepository(db.ConnectionString);
        await tasks.ClaimNextAsync(AuditContext.ForWorker("worker-1"), [type]);
        await tasks.CompleteAsync(task.ProcessingTaskId, AuditContext.ForWorker("worker-1"), null);
        await db.ExecAsync("UPDATE ductwork.Job SET State = 'Complete', CompletedUtc = SYSUTCDATETIME(), CompletedBy = @o, CompletionVersion = 1 WHERE JobId = @j;", ("@o", Owner), ("@j", job.JobId));

        var report = await Status().GetActivityAsync();

        Assert.DoesNotContain(report.ActiveTasks, t => t.TaskId == task.ProcessingTaskId);
        Assert.DoesNotContain(report.OpenJobs, j => j.JobId == job.JobId);
    }

    [Fact]
    public async Task People_are_listed_only_while_their_session_is_recent()
    {
        var (job, _) = await NewJobAsync();
        await db.ExecAsync(
            """
            INSERT INTO ductwork.ActivitySession (SessionId, JobId, UserEmail, WorkflowStep, StartedUtc, LastHeartbeatUtc, ActiveSeconds)
            VALUES ('live', @j, 'live@example.com', 'Review', DATEADD(MINUTE, -10, SYSUTCDATETIME()), DATEADD(SECOND, -20, SYSUTCDATETIME()), 60),
                   ('stale', @j, 'stale@example.com', 'Setup', DATEADD(HOUR, -3, SYSUTCDATETIME()), DATEADD(HOUR, -2, SYSUTCDATETIME()), 60);
            """, ("@j", job.JobId));

        var people = (await Status().GetActivityAsync()).PeopleOnJobs.Where(p => p.JobId == job.JobId).ToList();

        var live = Assert.Single(people);
        Assert.Equal(("live@example.com", "Review", job.Name), (live.UserEmail, live.Step, live.JobName));
    }

    [Fact]
    public async Task Stats_count_a_completed_job_with_its_time_its_baseline_and_its_active_hours()
    {
        var before = await Status().GetStatsAsync();
        var (job, _) = await NewJobAsync("stats-owner@example.com");
        await db.ExecAsync(
            """
            UPDATE ductwork.Job SET State = 'Complete', CompletionVersion = 1, BaselineManualHours = 10, CreatedUtc = DATEADD(DAY, -4, SYSUTCDATETIME()),
                   CompletedUtc = SYSUTCDATETIME(), CompletedBy = @o WHERE JobId = @j;
            INSERT INTO ductwork.ActivitySession (SessionId, JobId, UserEmail, StartedUtc, LastHeartbeatUtc, EndedUtc, ActiveSeconds)
            VALUES ('s1', @j, @o, DATEADD(DAY, -1, SYSUTCDATETIME()), SYSUTCDATETIME(), SYSUTCDATETIME(), 7200);
            """, ("@j", job.JobId), ("@o", "stats-owner@example.com"));

        var after = await Status().GetStatsAsync();

        Assert.Equal(before.TotalJobs + 1, after.TotalJobs);
        Assert.Equal(before.CompletedJobs + 1, after.CompletedJobs);
        Assert.Equal(before.JobsWithBaseline + 1, after.JobsWithBaseline);
        Assert.Equal((before.BaselineManualHours ?? 0) + 10, after.BaselineManualHours!.Value, 3);
        Assert.Equal((before.ActiveHoursOnThoseJobs ?? 0) + 2, after.ActiveHoursOnThoseJobs!.Value, 3);
        var owner = after.Owners.SingleOrDefault(o => o.OwnerEmail == "stats-owner@example.com");
        Assert.NotNull(owner);
        Assert.Equal((1, 1, 0), (owner!.Jobs, owner.Completed, owner.Open));
        Assert.Equal(before.JobsByState.Where(s => s.State == "Complete").Sum(s => s.Jobs) + 1, after.JobsByState.Single(s => s.State == "Complete").Jobs);
        Assert.NotNull(after.AverageDaysToComplete);
        Assert.NotNull(after.MedianDaysToComplete);
    }

    [Fact]
    public async Task Months_cover_the_period_asked_for_oldest_first_with_this_month_counting_new_jobs()
    {
        var before = await Status().GetStatsAsync(6);
        await NewJobAsync();

        var after = await Status().GetStatsAsync(6);

        Assert.Equal(6, after.Months.Count);
        Assert.Equal(after.Months.Select(m => m.Month).Order().ToList(), after.Months.Select(m => m.Month).ToList());
        Assert.Equal(DateTime.UtcNow.ToString("yyyy-MM"), after.Months[^1].Month);
        Assert.Equal(before.Months[^1].Created + 1, after.Months[^1].Created);
        Assert.Equal(60, (await Status().GetStatsAsync(500)).Months.Count);                      // held to five years
    }

    [Fact]
    public async Task Task_statistics_split_runs_by_how_they_ended()
    {
        var (job, token) = await NewJobAsync();
        var type = "stat-" + Guid.NewGuid().ToString("N")[..8];
        var ok = await QueueAsync(job, token, type);
        await QueueAsync(job, token, type);
        var tasks = new ProcessingTaskRepository(db.ConnectionString);
        await tasks.ClaimNextAsync(AuditContext.ForWorker("w"), [type]);
        await tasks.CompleteAsync(ok.ProcessingTaskId, AuditContext.ForWorker("w"), null);

        var stats = (await Status().GetStatsAsync()).Tasks.Single(t => t.TaskType == type);

        Assert.Equal((2, 1, 0, 0, 1), (stats.Runs, stats.Succeeded, stats.Failed, stats.Cancelled, stats.Active));
        Assert.NotNull(stats.AverageSeconds);
        Assert.NotNull(stats.LastFinishedUtc);
    }

    [Fact]
    public async Task Facts_report_the_applied_migrations_and_what_is_stuck()
    {
        var facts = await Status().GetFactsAsync();

        Assert.Equal(new MigrationRunner().Migrations.Select(m => m.Version).Order().ToList(), facts.AppliedVersions);
        Assert.True(facts.ExpiredLeases >= 0 && facts.QueuedOverFiveMinutes >= 0);

        var (job, token) = await NewJobAsync();
        var type = "old-" + Guid.NewGuid().ToString("N")[..8];
        var task = await QueueAsync(job, token, type);
        await db.ExecAsync("UPDATE ductwork.ProcessingTask SET CreatedUtc = DATEADD(MINUTE, -30, SYSUTCDATETIME()) WHERE ProcessingTaskId = @t;", ("@t", task.ProcessingTaskId));

        Assert.True((await Status().GetFactsAsync()).QueuedOverFiveMinutes > facts.QueuedOverFiveMinutes);
    }

    [Fact]
    public async Task Stalled_uploads_are_counted_apart_from_open_ones()
    {
        var before = await Status().GetActivityAsync();
        var (job, token) = await NewJobAsync();
        var root = Path.Combine(Path.GetTempPath(), "ductwork-status-up-" + Guid.NewGuid().ToString("N"));
        try
        {
            var uploads = new UploadService(ct => db.OpenAsync(), new FileSystemArtifactStore(root), new UploadSettings { ChunkBytes = 1000 });
            await uploads.BeginAsync(job.JobId, new BeginUpload("moving.pdf", 3000, null), token, Ctx(Editor));
            var dead = await uploads.BeginAsync(job.JobId, new BeginUpload("dead.pdf", 3000, null), token, Ctx(Editor));
            await db.ExecAsync("UPDATE ductwork.UploadSession SET LastActivityUtc = DATEADD(MINUTE, -30, SYSUTCDATETIME()) WHERE PublicId = @p;", ("@p", dead.PublicId));

            var after = await Status().GetActivityAsync();

            Assert.Equal(before.OpenUploads + 2, after.OpenUploads);
            Assert.Equal(before.StalledUploads + 1, after.StalledUploads);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }
}
