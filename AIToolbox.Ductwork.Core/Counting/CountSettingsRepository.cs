using System.Globalization;
using AIToolbox.Ductwork.Core.Jobs;
using Microsoft.Data.SqlClient;

namespace AIToolbox.Ductwork.Core.Counting;

/// <summary>
/// A person's own settings on the count sheet: the job's default waste allowance, how much leftover earns a warning, and an allowance for one line of the totals. They sit
/// beside a count that is computed and never typed, and never change it. Every change needs the edit lock and is audited.
/// </summary>
public sealed class CountSettingsRepository
{
    public const decimal MaxWastePercent = 200m;

    private readonly Func<CancellationToken, Task<SqlConnection>> _open;

    public CountSettingsRepository(Func<CancellationToken, Task<SqlConnection>> openConnection) => _open = openConnection;

    public async Task<CountSettings> GetAsync(long jobId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _open(cancellationToken);
        return await ReadAsync(connection, null, jobId, cancellationToken);
    }

    internal static async Task<CountSettings> ReadAsync(SqlConnection c, SqlTransaction? tx, long jobId, CancellationToken ct)
    {
        decimal defaultWaste = 0m, flag = CountSettings.StandardLeftoverFlagPercent;
        await using (var command = c.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = "SELECT DefaultWastePercent, LeftoverFlagPercent FROM ductwork.JobCountSetting WHERE JobId = @j;";
            command.Parameters.AddWithValue("@j", jobId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct)) { defaultWaste = reader.GetDecimal(0); flag = reader.GetDecimal(1); }
        }

        var lines = new Dictionary<string, decimal>(StringComparer.Ordinal);
        await using (var command = c.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = "SELECT LineKey, WastePercent FROM ductwork.TotalLineSetting WHERE JobId = @j;";
            command.Parameters.AddWithValue("@j", jobId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) lines[reader.GetString(0)] = reader.GetDecimal(1);
        }

        return new CountSettings(defaultWaste, flag, lines);
    }

    /// <summary>Sets the job's default allowance and/or the leftover share that earns a warning. A value left null is not changed.</summary>
    public Task<CountSettings> SetDefaultsAsync(long jobId, decimal? defaultWastePercent, decimal? leftoverFlagPercent, EditToken editToken, AuditContext context, CancellationToken cancellationToken = default) =>
        JobTxn.RunAsync(_open, jobId, context, cancellationToken, async t =>
        {
            t.RequireEditable();
            if (defaultWastePercent is { } w && (w < 0 || w > MaxWastePercent)) throw new JobRuleViolationException($"A waste allowance must be between 0 and {MaxWastePercent:0}%.");
            if (leftoverFlagPercent is { } f && (f < 0 || f > 100)) throw new JobRuleViolationException("The leftover that earns a warning must be between 0 and 100%.");
            var before = await ReadAsync(t.Connection, t.Transaction, jobId, t.Token);
            var waste = defaultWastePercent ?? before.DefaultWastePercent;
            var flag = leftoverFlagPercent ?? before.LeftoverFlagPercent;
            if (waste == before.DefaultWastePercent && flag == before.LeftoverFlagPercent) return before;

            // One statement, so two people setting it at once cannot both insert.
            await JobRepository.ExecAsync(t.Connection, t.Transaction,
                """
                MERGE ductwork.JobCountSetting WITH (HOLDLOCK) AS target
                USING (SELECT @j AS JobId) AS source ON target.JobId = source.JobId
                WHEN MATCHED THEN UPDATE SET DefaultWastePercent = @w, LeftoverFlagPercent = @f, UpdatedBy = @by, UpdatedUtc = SYSUTCDATETIME()
                WHEN NOT MATCHED THEN INSERT (JobId, DefaultWastePercent, LeftoverFlagPercent, UpdatedBy) VALUES (@j, @w, @f, @by);
                """, t.Token, ("@j", jobId), ("@w", waste), ("@f", flag), ("@by", JobRepository.Actor(context)));
            await t.AuditAtCurrentVersionAsync(new AuditEntry("count", "count-settings.defaults", $"Set the default waste allowance to {waste:0.##}% and the leftover warning to {flag:0.##}%.", "Job", t.Job.PublicId.ToString("D"),
                JobRepository.Json(new() { ["defaultWastePercent"] = before.DefaultWastePercent, ["leftoverFlagPercent"] = before.LeftoverFlagPercent }),
                JobRepository.Json(new() { ["defaultWastePercent"] = waste, ["leftoverFlagPercent"] = flag })));
            return await ReadAsync(t.Connection, t.Transaction, jobId, t.Token);
        }, editToken, requires: JobCapability.Edit);

    /// <summary>Sets the waste allowance of one line of the totals, or (with null) takes it off so the job's default applies again.</summary>
    public Task<CountSettings> SetLineWasteAsync(long jobId, string lineKey, decimal? wastePercent, EditToken editToken, AuditContext context, CancellationToken cancellationToken = default) =>
        JobTxn.RunAsync(_open, jobId, context, cancellationToken, async t =>
        {
            t.RequireEditable();
            if (string.IsNullOrWhiteSpace(lineKey) || lineKey.Length > 450) throw new JobRuleViolationException("That line cannot be identified.");
            if (wastePercent is { } w && (w < 0 || w > MaxWastePercent)) throw new JobRuleViolationException($"A waste allowance must be between 0 and {MaxWastePercent:0}%.");
            var before = await ReadAsync(t.Connection, t.Transaction, jobId, t.Token);
            var had = before.LineWastePercent.TryGetValue(lineKey, out var existing);
            if (wastePercent is null && !had) return before;
            if (wastePercent is { } same && had && same == existing) return before;

            if (wastePercent is null)
                await JobRepository.ExecAsync(t.Connection, t.Transaction, "DELETE FROM ductwork.TotalLineSetting WHERE JobId = @j AND LineKey = @k;", t.Token, ("@j", jobId), ("@k", lineKey));
            else
                await JobRepository.ExecAsync(t.Connection, t.Transaction,
                    """
                    MERGE ductwork.TotalLineSetting WITH (HOLDLOCK) AS target
                    USING (SELECT @j AS JobId, @k AS LineKey) AS source ON target.JobId = source.JobId AND target.LineKey = source.LineKey
                    WHEN MATCHED THEN UPDATE SET WastePercent = @w, UpdatedBy = @by, UpdatedUtc = SYSUTCDATETIME()
                    WHEN NOT MATCHED THEN INSERT (JobId, LineKey, WastePercent, UpdatedBy) VALUES (@j, @k, @w, @by);
                    """, t.Token, ("@j", jobId), ("@k", lineKey), ("@w", wastePercent), ("@by", JobRepository.Actor(context)));

            await t.AuditAtCurrentVersionAsync(new AuditEntry("count", "count-settings.line-waste",
                wastePercent is null ? "Took the waste allowance off a line, so the default applies." : $"Set a waste allowance of {wastePercent:0.##}% on a line.", "Job", t.Job.PublicId.ToString("D"),
                JobRepository.Json(new() { ["line"] = lineKey, ["wastePercent"] = had ? existing : null }), JobRepository.Json(new() { ["line"] = lineKey, ["wastePercent"] = wastePercent })));
            return await ReadAsync(t.Connection, t.Transaction, jobId, t.Token);
        }, editToken, requires: JobCapability.Edit);
}
