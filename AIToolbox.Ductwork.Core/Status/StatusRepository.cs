using AIToolbox.Ductwork.Core.Data;
using Microsoft.Data.SqlClient;

namespace AIToolbox.Ductwork.Core.Status;

/// <summary>A processing task that is waiting or running, with the job it belongs to and who started it.</summary>
public sealed record ActiveTaskRow(
    long TaskId, long JobId, string JobName, string OwnerEmail, string TaskType, string Status, string StartedBy, DateTime QueuedUtc, DateTime? StartedUtc,
    int ProgressDone, int? ProgressTotal, string? ProgressMessage, int Attempt, int MaxAttempts, string? Worker, bool CancelRequested, bool SendsToHostedModel);

/// <summary>A job that has not been completed or closed: it is still being worked on, or is waiting to be.</summary>
public sealed record OpenJobRow(
    long JobId, string Name, string OwnerEmail, string CreatedBy, string State, DateTime CreatedUtc, DateTime UpdatedUtc, string ReviewLevel,
    int Members, int Items, int ActiveTasks, string? EditingBy, DateTime? LastActivityUtc);

/// <summary>Someone with the job open right now: a browser session that has been heard from in the last two minutes.</summary>
public sealed record PersonOnJobRow(string UserEmail, long JobId, string JobName, string? Step, DateTime SessionStartedUtc, DateTime LastSeenUtc);

public sealed record ActiveArchiveRow(long JobId, string JobName, string Kind, string Status, string RequestedBy, DateTime RequestedUtc, string? Message, long ProgressDone, long? ProgressTotal);

public sealed record StateCount(string State, int Jobs);

/// <summary>
/// What is happening on the instance right now. Lists carry the total they were cut from, so a screen can say "showing 200 of 913" instead of
/// quietly showing a part of it.
/// </summary>
public sealed record ActivityReport
{
    public required DateTime AsOfUtc { get; init; }
    public required IReadOnlyList<StateCount> JobsByState { get; init; }
    public required int TasksQueued { get; init; }
    public required int TasksRunning { get; init; }
    public required int JobsWithActiveTasks { get; init; }
    public double? OldestQueuedSeconds { get; init; }
    public required IReadOnlyList<ActiveTaskRow> ActiveTasks { get; init; }
    public required int ActiveTasksTotal { get; init; }
    public required IReadOnlyList<OpenJobRow> OpenJobs { get; init; }
    public required int OpenJobsTotal { get; init; }
    public required IReadOnlyList<PersonOnJobRow> PeopleOnJobs { get; init; }
    public required IReadOnlyList<ActiveArchiveRow> ArchiveOperations { get; init; }
    public required int OpenUploads { get; init; }

    /// <summary>Open uploads with no piece in the last ten minutes: a closed page or a failed request left them holding a job's upload slot.</summary>
    public int StalledUploads { get; init; }
}

public sealed record MonthCount(string Month, int Created, int Completed);

public sealed record TaskTypeStats(string TaskType, int Runs, int Succeeded, int Failed, int Cancelled, int Active, double? AverageSeconds, int Retries, DateTime? LastFinishedUtc);

public sealed record OwnerStats(string OwnerEmail, int Jobs, int Open, int Completed, int Closed);

public sealed record ItemStats(long Total, long Proposed, long Verified, long Rejected, long AddedByHand, int JobsWithItems);

/// <summary>How well past jobs went. Averages say how many jobs they are over, so a figure from three jobs is not mistaken for one from three hundred.</summary>
public sealed record StatsReport
{
    public required DateTime AsOfUtc { get; init; }
    public required int TotalJobs { get; init; }
    public required IReadOnlyList<StateCount> JobsByState { get; init; }
    public required IReadOnlyList<MonthCount> Months { get; init; }
    public required int CompletedJobs { get; init; }
    public double? AverageDaysToComplete { get; init; }
    public double? MedianDaysToComplete { get; init; }
    public double? AverageActiveHoursPerCompletedJob { get; init; }
    public required int JobsWithBaseline { get; init; }
    public double? BaselineManualHours { get; init; }
    public double? ActiveHoursOnThoseJobs { get; init; }
    public required ItemStats Items { get; init; }
    public required IReadOnlyList<TaskTypeStats> Tasks { get; init; }
    public required IReadOnlyList<OwnerStats> Owners { get; init; }
    public required int OwnersTotal { get; init; }
    public required int ReportsIssued { get; init; }
    public required int ArchivedJobs { get; init; }
}

/// <summary>The read-only queries behind the administrator's status page. Nothing here changes anything.</summary>
public sealed class StatusRepository
{
    public const int MaxRows = 200;
    private static readonly string[] OpenStates = ["Draft", "InReview", "Completing"];

    private readonly Func<CancellationToken, Task<SqlConnection>> _open;

    public StatusRepository(Func<CancellationToken, Task<SqlConnection>> openConnection) => _open = openConnection;

    public StatusRepository(string connectionString)
        : this(async ct =>
        {
            var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(ct);
            return connection;
        })
    {
    }

    private static DateTime? Dt(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDateTime(i);
    private static string? Str(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private static double? Dbl(SqlDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToDouble(r.GetValue(i));

    private static async Task<List<T>> ReadAsync<T>(SqlConnection c, string sql, Func<SqlDataReader, T> map, CancellationToken ct, params (string, object?)[] args)
    {
        await using var command = c.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var rows = new List<T>();
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) rows.Add(map(r));
        return rows;
    }

    private static async Task<T> ScalarAsync<T>(SqlConnection c, string sql, CancellationToken ct, params (string, object?)[] args)
    {
        await using var command = c.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var value1 = await command.ExecuteScalarAsync(ct);
        return value1 is null or DBNull ? default! : (T)Convert.ChangeType(value1, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
    }

    private static Task<List<StateCount>> StatesAsync(SqlConnection c, CancellationToken ct) =>
        ReadAsync(c, "SELECT State, COUNT(*) FROM ductwork.Job GROUP BY State ORDER BY COUNT(*) DESC;", r => new StateCount(r.GetString(0), r.GetInt32(1)), ct);

    // ------------------------------------------------------------------ now

    public async Task<ActivityReport> GetActivityAsync(CancellationToken ct = default)
    {
        await using var c = await _open(ct);

        var tasks = await ReadAsync(c,
            """
            SELECT TOP (@n) t.ProcessingTaskId, t.JobId, j.Name, j.OwnerEmail, t.TaskType, t.Status, t.CreatedBy, t.CreatedUtc, t.StartedUtc, t.ProgressDone, t.ProgressTotal,
                   t.ProgressMessage, t.Attempt, t.MaxAttempts, t.LeaseOwner, t.CancelRequested, t.SendsDrawingContentToHostedModel
            FROM ductwork.ProcessingTask t JOIN ductwork.Job j ON j.JobId = t.JobId
            WHERE t.Status IN ('Queued', 'Running')
            ORDER BY CASE t.Status WHEN 'Running' THEN 0 ELSE 1 END, t.ProcessingTaskId;
            """,
            r => new ActiveTaskRow(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetDateTime(7), Dt(r, 8),
                r.GetInt32(9), r.IsDBNull(10) ? null : r.GetInt32(10), Str(r, 11), r.GetInt32(12), r.GetInt32(13), Str(r, 14), r.GetBoolean(15), r.GetBoolean(16)), ct, ("@n", MaxRows));

        await using var counts = c.CreateCommand();
        counts.CommandText =
            """
            SELECT SUM(CASE WHEN Status = 'Queued' THEN 1 ELSE 0 END), SUM(CASE WHEN Status = 'Running' THEN 1 ELSE 0 END), COUNT(DISTINCT JobId),
                   DATEDIFF(SECOND, MIN(CASE WHEN Status = 'Queued' THEN CreatedUtc END), SYSUTCDATETIME())
            FROM ductwork.ProcessingTask WHERE Status IN ('Queued', 'Running');
            """;
        int queued, running, jobsWithTasks;
        double? oldest;
        await using (var r = await counts.ExecuteReaderAsync(ct))
        {
            await r.ReadAsync(ct);
            queued = r.IsDBNull(0) ? 0 : r.GetInt32(0);
            running = r.IsDBNull(1) ? 0 : r.GetInt32(1);
            jobsWithTasks = r.GetInt32(2);
            oldest = Dbl(r, 3);
        }

        var open = await ReadAsync(c,
            """
            SELECT TOP (@n) j.JobId, j.Name, j.OwnerEmail, j.CreatedBy, j.State, j.CreatedUtc, j.UpdatedUtc, j.ReviewLevel,
                   (SELECT COUNT(*) FROM ductwork.JobMember m WHERE m.JobId = j.JobId),
                   (SELECT COUNT(*) FROM ductwork.Entity e WHERE e.JobId = j.JobId),
                   (SELECT COUNT(*) FROM ductwork.ProcessingTask t WHERE t.JobId = j.JobId AND t.Status IN ('Queued', 'Running')),
                   (SELECT l.HolderUserEmail FROM ductwork.JobEditLock l WHERE l.JobId = j.JobId AND l.ExpiresUtc > SYSUTCDATETIME()),
                   (SELECT MAX(s.LastHeartbeatUtc) FROM ductwork.ActivitySession s WHERE s.JobId = j.JobId)
            FROM ductwork.Job j
            WHERE j.State IN ('Draft', 'InReview', 'Completing')
            ORDER BY j.UpdatedUtc DESC;
            """,
            r => new OpenJobRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetDateTime(5), r.GetDateTime(6), r.GetString(7), r.GetInt32(8),
                r.GetInt32(9), r.GetInt32(10), Str(r, 11), Dt(r, 12)), ct, ("@n", MaxRows));
        var openTotal = await ScalarAsync<int>(c, "SELECT COUNT(*) FROM ductwork.Job WHERE State IN ('Draft', 'InReview', 'Completing');", ct);

        var people = await ReadAsync(c,
            """
            SELECT s.UserEmail, s.JobId, j.Name, s.WorkflowStep, s.StartedUtc, s.LastHeartbeatUtc
            FROM ductwork.ActivitySession s JOIN ductwork.Job j ON j.JobId = s.JobId
            WHERE s.EndedUtc IS NULL AND s.LastHeartbeatUtc > DATEADD(MINUTE, -2, SYSUTCDATETIME())
            ORDER BY s.UserEmail, j.Name;
            """,
            r => new PersonOnJobRow(r.GetString(0), r.GetInt64(1), r.GetString(2), Str(r, 3), r.GetDateTime(4), r.GetDateTime(5)), ct);

        var archives = await ReadAsync(c,
            """
            SELECT o.JobId, j.Name, o.Kind, o.Status, o.RequestedBy, o.RequestedUtc, o.Message, o.ProgressDone, o.ProgressTotal
            FROM ductwork.ArchiveOperation o JOIN ductwork.Job j ON j.JobId = o.JobId
            WHERE o.Status IN ('Queued', 'Running') ORDER BY o.OperationId;
            """,
            r => new ActiveArchiveRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetDateTime(5), Str(r, 6), r.GetInt64(7), r.IsDBNull(8) ? null : r.GetInt64(8)), ct);

        var uploads = await ScalarAsync<int>(c, "SELECT COUNT(*) FROM ductwork.UploadSession WHERE Status = 'Open' AND ExpiresUtc > SYSUTCDATETIME();", ct);
        var stalledUploads = await ScalarAsync<int>(c,
            "SELECT COUNT(*) FROM ductwork.UploadSession WHERE Status = 'Open' AND ExpiresUtc > SYSUTCDATETIME() AND LastActivityUtc < DATEADD(MINUTE, -10, SYSUTCDATETIME());", ct);

        return new ActivityReport
        {
            AsOfUtc = DateTime.UtcNow, JobsByState = await StatesAsync(c, ct), TasksQueued = queued, TasksRunning = running, JobsWithActiveTasks = jobsWithTasks, OldestQueuedSeconds = oldest,
            ActiveTasks = tasks, ActiveTasksTotal = queued + running, OpenJobs = open, OpenJobsTotal = openTotal, PeopleOnJobs = people, ArchiveOperations = archives, OpenUploads = uploads, StalledUploads = stalledUploads
        };
    }

    // ------------------------------------------------------------------ past

    public async Task<StatsReport> GetStatsAsync(int months = 12, CancellationToken ct = default)
    {
        months = Math.Clamp(months, 1, 60);
        await using var c = await _open(ct);
        var states = await StatesAsync(c, ct);

        var monthly = await ReadAsync(c,
            """
            WITH m AS (SELECT DATEFROMPARTS(YEAR(SYSUTCDATETIME()), MONTH(SYSUTCDATETIME()), 1) AS Start
                       UNION ALL SELECT DATEADD(MONTH, -1, Start) FROM m WHERE Start > DATEADD(MONTH, -@months + 1, DATEFROMPARTS(YEAR(SYSUTCDATETIME()), MONTH(SYSUTCDATETIME()), 1)))
            SELECT FORMAT(m.Start, 'yyyy-MM'),
                   (SELECT COUNT(*) FROM ductwork.Job j WHERE j.CreatedUtc >= m.Start AND j.CreatedUtc < DATEADD(MONTH, 1, m.Start)),
                   (SELECT COUNT(*) FROM ductwork.Job j WHERE j.CompletedUtc >= m.Start AND j.CompletedUtc < DATEADD(MONTH, 1, m.Start))
            FROM m ORDER BY m.Start OPTION (MAXRECURSION 100);
            """,
            r => new MonthCount(r.GetString(0), r.GetInt32(1), r.GetInt32(2)), ct, ("@months", months));

        await using var done = c.CreateCommand();
        done.CommandText =
            """
            WITH per AS (
                SELECT j.JobId, j.BaselineManualHours,
                       DATEDIFF(MINUTE, j.CreatedUtc, j.CompletedUtc) / 1440.0 AS Days,
                       ISNULL((SELECT SUM(s.ActiveSeconds) FROM ductwork.ActivitySession s WHERE s.JobId = j.JobId), 0) / 3600.0 AS ActiveHours
                FROM ductwork.Job j WHERE j.CompletedUtc IS NOT NULL)
            SELECT COUNT(*), AVG(Days), AVG(ActiveHours),
                   (SELECT TOP (1) PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY Days) OVER () FROM per),
                   SUM(CASE WHEN BaselineManualHours IS NOT NULL THEN 1 ELSE 0 END),
                   SUM(BaselineManualHours),
                   SUM(CASE WHEN BaselineManualHours IS NOT NULL THEN ActiveHours END)
            FROM per;
            """;
        int completed, withBaseline;
        double? avgDays, avgActive, median, baseline, activeOnBaseline;
        await using (var r = await done.ExecuteReaderAsync(ct))
        {
            await r.ReadAsync(ct);
            completed = r.GetInt32(0);
            avgDays = Dbl(r, 1);
            avgActive = Dbl(r, 2);
            median = Dbl(r, 3);
            withBaseline = r.IsDBNull(4) ? 0 : r.GetInt32(4);
            baseline = Dbl(r, 5);
            activeOnBaseline = Dbl(r, 6);
        }

        var items = (await ReadAsync(c,
            """
            SELECT COUNT(*), SUM(CASE WHEN ReviewStatus = 'Proposed' THEN 1 ELSE 0 END), SUM(CASE WHEN ReviewStatus = 'Verified' THEN 1 ELSE 0 END),
                   SUM(CASE WHEN ReviewStatus = 'Rejected' THEN 1 ELSE 0 END), SUM(CASE WHEN ReviewStatus = 'Manual' THEN 1 ELSE 0 END), COUNT(DISTINCT JobId)
            FROM ductwork.Entity;
            """,
            r => new ItemStats(r.GetInt32(0), r.IsDBNull(1) ? 0 : r.GetInt32(1), r.IsDBNull(2) ? 0 : r.GetInt32(2), r.IsDBNull(3) ? 0 : r.GetInt32(3), r.IsDBNull(4) ? 0 : r.GetInt32(4), r.GetInt32(5)), ct)).Single();

        var tasks = await ReadAsync(c,
            """
            SELECT TaskType, COUNT(*), SUM(CASE WHEN Status = 'Succeeded' THEN 1 ELSE 0 END), SUM(CASE WHEN Status = 'Failed' THEN 1 ELSE 0 END),
                   SUM(CASE WHEN Status = 'Cancelled' THEN 1 ELSE 0 END), SUM(CASE WHEN Status IN ('Queued', 'Running') THEN 1 ELSE 0 END),
                   AVG(CASE WHEN Status = 'Succeeded' AND StartedUtc IS NOT NULL AND FinishedUtc IS NOT NULL THEN CAST(DATEDIFF(SECOND, StartedUtc, FinishedUtc) AS FLOAT) END),
                   SUM(CASE WHEN Attempt > 1 THEN Attempt - 1 ELSE 0 END), MAX(FinishedUtc)
            FROM ductwork.ProcessingTask GROUP BY TaskType ORDER BY COUNT(*) DESC;
            """,
            r => new TaskTypeStats(r.GetString(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), Dbl(r, 6), r.GetInt32(7), Dt(r, 8)), ct);

        var owners = await ReadAsync(c,
            """
            SELECT TOP (@n) OwnerEmail, COUNT(*), SUM(CASE WHEN State IN ('Draft', 'InReview', 'Completing') THEN 1 ELSE 0 END),
                   SUM(CASE WHEN CompletedUtc IS NOT NULL THEN 1 ELSE 0 END), SUM(CASE WHEN State = 'Closed' OR ClosedUtc IS NOT NULL THEN 1 ELSE 0 END)
            FROM ductwork.Job GROUP BY OwnerEmail ORDER BY COUNT(*) DESC, OwnerEmail;
            """,
            r => new OwnerStats(r.GetString(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4)), ct, ("@n", 25));
        var ownersTotal = await ScalarAsync<int>(c, "SELECT COUNT(DISTINCT OwnerEmail) FROM ductwork.Job;", ct);

        return new StatsReport
        {
            AsOfUtc = DateTime.UtcNow, TotalJobs = states.Sum(s => s.Jobs), JobsByState = states, Months = monthly, CompletedJobs = completed, AverageDaysToComplete = avgDays,
            MedianDaysToComplete = median, AverageActiveHoursPerCompletedJob = avgActive, JobsWithBaseline = withBaseline, BaselineManualHours = baseline, ActiveHoursOnThoseJobs = activeOnBaseline,
            Items = items, Tasks = tasks, Owners = owners, OwnersTotal = ownersTotal,
            ReportsIssued = await ScalarAsync<int>(c, "SELECT COUNT(*) FROM ductwork.JobReport;", ct),
            ArchivedJobs = await ScalarAsync<int>(c, "SELECT COUNT(*) FROM ductwork.Job WHERE State = 'Archived';", ct)
        };
    }

    // ------------------------------------------------------------------ for the checks

    /// <summary>Counts the checks need that are cheaper to ask the database directly than to build from the full reports.</summary>
    public async Task<StatusFacts> GetFactsAsync(CancellationToken ct = default)
    {
        await using var c = await _open(ct);
        return new StatusFacts(
            AppliedVersions: await ReadAsync(c, $"SELECT Version FROM {MigrationRunner.Schema}.SchemaVersion ORDER BY Version;", r => r.GetInt32(0), ct),
            ExpiredLeases: await ScalarAsync<int>(c, "SELECT COUNT(*) FROM ductwork.ProcessingTask WHERE Status = 'Running' AND LeaseExpiresUtc < DATEADD(MINUTE, -5, SYSUTCDATETIME());", ct),
            QueuedOverFiveMinutes: await ScalarAsync<int>(c, "SELECT COUNT(*) FROM ductwork.ProcessingTask WHERE Status = 'Queued' AND CreatedUtc < DATEADD(MINUTE, -5, SYSUTCDATETIME()) AND (NotBeforeUtc IS NULL OR NotBeforeUtc < SYSUTCDATETIME());", ct),
            FailedArchiveOperations: await ScalarAsync<int>(c, "SELECT COUNT(*) FROM ductwork.ArchiveOperation o WHERE o.Status = 'Failed' AND o.OperationId = (SELECT MAX(x.OperationId) FROM ductwork.ArchiveOperation x WHERE x.JobId = o.JobId);", ct),
            EvaluationRuns: await ScalarAsync<int>(c, "SELECT COUNT(*) FROM ductwork.EvalRun;", ct),
            ActiveBindings: await ScalarAsync<int>(c, "SELECT COUNT(*) FROM ductwork.TaskBinding WHERE RetiredUtc IS NULL;", ct),
            RetryingArchiveMessages: await ReadAsync(c,
                """
                SELECT TOP (3) j.Name + ': ' + ISNULL(o.Message, 'no message')
                FROM ductwork.ArchiveOperation o JOIN ductwork.Job j ON j.JobId = o.JobId
                WHERE o.Status = 'Queued' AND o.Attempt >= 1 ORDER BY o.OperationId DESC;
                """, r => r.GetString(0), ct));
    }
}

public sealed record StatusFacts(
    IReadOnlyList<int> AppliedVersions, int ExpiredLeases, int QueuedOverFiveMinutes, int FailedArchiveOperations, int EvaluationRuns, int ActiveBindings,
    IReadOnlyList<string> RetryingArchiveMessages);
