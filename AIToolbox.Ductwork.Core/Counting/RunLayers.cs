using System.Globalization;
using System.Text.RegularExpressions;
using AIToolbox.Ductwork.Core.Jobs;
using Microsoft.Data.SqlClient;

namespace AIToolbox.Ductwork.Core.Counting;

/// <summary>A group of a job's traced runs with one colour on the sheet. It only changes how runs are shown, never what is counted.</summary>
public sealed record RunLayerRecord
{
    public long RunLayerId { get; init; }
    public Guid PublicId { get; init; }
    public long JobId { get; init; }
    public required string Name { get; init; }
    public required string Color { get; init; }
    public int Revision { get; init; }
    public required string CreatedBy { get; init; }
    public DateTime CreatedUtc { get; init; }
    public string? UpdatedBy { get; init; }
    public DateTime? UpdatedUtc { get; init; }
    /// <summary>How many runs are on this layer.</summary>
    public int ItemCount { get; init; }
}

public sealed record RunLayerEdit
{
    public string? Name { get; init; }
    public string? Color { get; init; }
}

/// <summary>A job's run layers. Every change needs the edit lock, is audited, and says which revision it was made against.</summary>
public sealed partial class RunLayerRepository
{
    public const int MaxLayersPerJob = 200;

    /// <summary>The colours new layers take in turn, chosen to be easy to tell apart from each other and from the blue and green of the review marks.</summary>
    public static readonly IReadOnlyList<string> Palette = ["#2563eb", "#ea580c", "#0d9488", "#a16207", "#4f46e5", "#be123c", "#0369a1", "#4d7c0f"];

    private const string Columns =
        "l.RunLayerId, l.PublicId, l.JobId, l.Name, l.Color, l.Revision, l.CreatedBy, l.CreatedUtc, l.UpdatedBy, l.UpdatedUtc, (SELECT COUNT(*) FROM ductwork.Entity e WHERE e.RunLayerId = l.RunLayerId)";

    private readonly Func<CancellationToken, Task<SqlConnection>> _open;

    public RunLayerRepository(Func<CancellationToken, Task<SqlConnection>> openConnection) => _open = openConnection;

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex ColorPattern();

    public async Task<IReadOnlyList<RunLayerRecord>> ListByJobAsync(long jobId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _open(cancellationToken);
        return await ReadAsync(connection, null, "WHERE l.JobId = @j ORDER BY l.Name", cancellationToken, ("@j", jobId));
    }

    public async Task<RunLayerRecord?> GetAsync(long runLayerId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _open(cancellationToken);
        return (await ReadAsync(connection, null, "WHERE l.RunLayerId = @id", cancellationToken, ("@id", runLayerId))).SingleOrDefault();
    }

    public Task<RunLayerRecord> CreateAsync(long jobId, string name, string? color, EditToken editToken, AuditContext context, CancellationToken cancellationToken = default) =>
        JobTxn.RunAsync(_open, jobId, context, cancellationToken, async t =>
        {
            t.RequireEditable();
            var (display, normalized) = Normalize(name);
            if (await CountAsync(t, jobId) >= MaxLayersPerJob) throw new JobRuleViolationException($"A job can have at most {MaxLayersPerJob} run layers.");
            if (await ScalarAsync(t, "SELECT COUNT(*) FROM ductwork.RunLayer WHERE JobId = @j AND NameNormalized = @n;", ("@j", jobId), ("@n", normalized)) is not (int and 0))
                throw new JobRuleViolationException($"This job already has a layer called \"{display}\".");

            var chosen = color is null ? await NextColorAsync(t, jobId) : ValidateColor(color);
            var id = Convert.ToInt64(await ScalarAsync(t,
                "INSERT INTO ductwork.RunLayer (JobId, Name, NameNormalized, Color, CreatedBy) OUTPUT INSERTED.RunLayerId VALUES (@j, @name, @norm, @color, @by);",
                ("@j", jobId), ("@name", display), ("@norm", normalized), ("@color", chosen), ("@by", JobRepository.Actor(context))), CultureInfo.InvariantCulture);
            var created = (await ReadAsync(t.Connection, t.Transaction, "WHERE l.RunLayerId = @id", t.Token, ("@id", id))).Single();
            await t.AuditAtCurrentVersionAsync(new AuditEntry("review", "runlayer.created", $"Added the run layer \"{display}\".", "RunLayer", created.PublicId.ToString("D"), null, Describe(created)));
            return created;
        }, editToken, requires: JobCapability.Edit);

    public Task<RunLayerRecord> UpdateAsync(long runLayerId, RunLayerEdit edit, int expectedRevision, EditToken editToken, AuditContext context, CancellationToken cancellationToken = default) =>
        InLayerAsync(runLayerId, context, cancellationToken, editToken, async (t, current) =>
        {
            t.RequireEditable();
            if (current.Revision != expectedRevision) throw new EntityConflictException(expectedRevision, current.Revision);

            var name = current.Name;
            var normalized = Normalize(current.Name).Normalized;
            if (edit.Name is not null)
            {
                (name, normalized) = Normalize(edit.Name);
                if (normalized != Normalize(current.Name).Normalized
                    && await ScalarAsync(t, "SELECT COUNT(*) FROM ductwork.RunLayer WHERE JobId = @j AND NameNormalized = @n;", ("@j", current.JobId), ("@n", normalized)) is not (int and 0))
                    throw new JobRuleViolationException($"This job already has a layer called \"{name}\".");
            }

            var color = edit.Color is null ? current.Color : ValidateColor(edit.Color);
            if (name == current.Name && color == current.Color) return current;

            await JobRepository.ExecAsync(t.Connection, t.Transaction,
                "UPDATE ductwork.RunLayer SET Name = @name, NameNormalized = @norm, Color = @color, Revision = Revision + 1, UpdatedBy = @by, UpdatedUtc = SYSUTCDATETIME() WHERE RunLayerId = @id AND Revision = @cur;",
                t.Token, ("@name", name), ("@norm", normalized), ("@color", color), ("@by", JobRepository.Actor(context)), ("@id", runLayerId), ("@cur", current.Revision));
            var updated = (await ReadAsync(t.Connection, t.Transaction, "WHERE l.RunLayerId = @id", t.Token, ("@id", runLayerId))).Single();
            await t.AuditAtCurrentVersionAsync(new AuditEntry("review", "runlayer.edited", $"Edited the run layer \"{current.Name}\".", "RunLayer", current.PublicId.ToString("D"), Describe(current), Describe(updated)));
            return updated;
        });

    /// <summary>Removes a layer nothing is on. A layer with runs on it is not removed: move the runs first, so nothing is quietly regrouped.</summary>
    public Task<bool> DeleteAsync(long runLayerId, EditToken editToken, AuditContext context, CancellationToken cancellationToken = default) =>
        InLayerAsync(runLayerId, context, cancellationToken, editToken, async (t, current) =>
        {
            t.RequireEditable();
            if (current.ItemCount > 0) throw new JobRuleViolationException($"{current.ItemCount} run(s) are on the layer \"{current.Name}\". Move them to another layer first.");
            await JobRepository.ExecAsync(t.Connection, t.Transaction, "DELETE FROM ductwork.RunLayer WHERE RunLayerId = @id;", t.Token, ("@id", runLayerId));
            await t.AuditAtCurrentVersionAsync(new AuditEntry("review", "runlayer.removed", $"Removed the run layer \"{current.Name}\".", "RunLayer", current.PublicId.ToString("D"), Describe(current), null));
            return true;
        });

    // ------------------------------------------------------------------ used when a run is created

    /// <summary>
    /// The layer a new run goes on when nobody chose one: the job's layer named after the run's type and size, made if it is not there yet.
    /// Returns null (the run goes on no layer) rather than failing the run when the job already has the most layers allowed.
    /// </summary>
    internal static async Task<long?> FindOrCreateForAsync(JobTxn t, string type, string? size)
    {
        var name = string.IsNullOrWhiteSpace(size) ? type : $"{type} {size}";
        var (display, normalized) = Normalize(name);
        // One statement takes the range lock, so two runs created together cannot both make the layer.
        var id = await ScalarAsync(t,
            """
            SELECT RunLayerId FROM ductwork.RunLayer WITH (UPDLOCK, HOLDLOCK) WHERE JobId = @j AND NameNormalized = @n;
            """, ("@j", t.Job.JobId), ("@n", normalized));
        if (id is long found) return found;
        if (await CountAsync(t, t.Job.JobId) >= MaxLayersPerJob) return null;

        var created = await ScalarAsync(t,
            "INSERT INTO ductwork.RunLayer (JobId, Name, NameNormalized, Color, CreatedBy) OUTPUT INSERTED.RunLayerId VALUES (@j, @name, @norm, @color, @by);",
            ("@j", t.Job.JobId), ("@name", display), ("@norm", normalized), ("@color", await NextColorAsync(t, t.Job.JobId)), ("@by", JobRepository.Actor(t.Context)));
        await t.AuditAtCurrentVersionAsync(new AuditEntry("review", "runlayer.created", $"Added the run layer \"{display}\" for a new run.", "RunLayer", null, null, null));
        return Convert.ToInt64(created, CultureInfo.InvariantCulture);
    }

    /// <summary>Checks a layer a person chose is on this job.</summary>
    internal static async Task RequireOnJobAsync(JobTxn t, long runLayerId)
    {
        if (await ScalarAsync(t, "SELECT JobId FROM ductwork.RunLayer WHERE RunLayerId = @id;", ("@id", runLayerId)) is not long jobId || jobId != t.Job.JobId)
            throw new JobRuleViolationException("That layer is not on this job.");
    }

    // ------------------------------------------------------------------ helpers

    public static (string Display, string Normalized) Normalize(string? name)
    {
        var display = string.Join(' ', (name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (display.Length == 0) throw new JobRuleViolationException("A layer needs a name.");
        if (display.Length > 100) display = display[..100];
        return (display, display.ToLowerInvariant());
    }

    public static string ValidateColor(string color)
    {
        var trimmed = color.Trim();
        if (!ColorPattern().IsMatch(trimmed)) throw new JobRuleViolationException("A colour is written as #rrggbb, for example #2563eb.");
        return trimmed.ToLowerInvariant();
    }

    private static async Task<string> NextColorAsync(JobTxn t, long jobId) => Palette[await CountAsync(t, jobId) % Palette.Count];

    private static string Describe(RunLayerRecord l) => JobRepository.Json(new() { ["name"] = l.Name, ["color"] = l.Color });

    private async Task<T> InLayerAsync<T>(long runLayerId, AuditContext context, CancellationToken ct, EditToken editToken, Func<JobTxn, RunLayerRecord, Task<T>> body)
    {
        var existing = await GetAsync(runLayerId, ct) ?? throw new KeyNotFoundException($"Layer {runLayerId} does not exist.");
        return await JobTxn.RunAsync(_open, existing.JobId, context, ct, async t =>
        {
            var current = (await ReadAsync(t.Connection, t.Transaction, "WHERE l.RunLayerId = @id", t.Token, ("@id", runLayerId))).SingleOrDefault()
                ?? throw new KeyNotFoundException($"Layer {runLayerId} no longer exists.");
            return await body(t, current);
        }, editToken, requires: JobCapability.Edit);
    }

    private static async Task<int> CountAsync(JobTxn t, long jobId) =>
        Convert.ToInt32(await ScalarAsync(t, "SELECT COUNT(*) FROM ductwork.RunLayer WHERE JobId = @j;", ("@j", jobId)), CultureInfo.InvariantCulture);

    private static async Task<object?> ScalarAsync(JobTxn t, string sql, params (string Name, object? Value)[] args)
    {
        await using var command = t.Connection.CreateCommand();
        command.Transaction = t.Transaction;
        command.CommandText = sql;
        foreach (var (name, value) in args) JobRepository.P(command, name, value);
        return await command.ExecuteScalarAsync(t.Token);
    }

    private static async Task<List<RunLayerRecord>> ReadAsync(SqlConnection c, SqlTransaction? tx, string where, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        await using var command = c.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"SELECT {Columns} FROM ductwork.RunLayer l {where};";
        foreach (var (name, value) in args) JobRepository.P(command, name, value);
        var list = new List<RunLayerRecord>();
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new RunLayerRecord
            {
                RunLayerId = r.GetInt64(0), PublicId = r.GetGuid(1), JobId = r.GetInt64(2), Name = r.GetString(3), Color = r.GetString(4), Revision = r.GetInt32(5),
                CreatedBy = r.GetString(6), CreatedUtc = r.GetDateTime(7), UpdatedBy = r.IsDBNull(8) ? null : r.GetString(8), UpdatedUtc = r.IsDBNull(9) ? null : r.GetDateTime(9), ItemCount = r.GetInt32(10)
            });
        return list;
    }
}
