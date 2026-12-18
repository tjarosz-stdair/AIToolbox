using AIToolbox.Ductwork.Core.Data;
using AIToolbox.Web.Data;
using Microsoft.Data.SqlClient;

namespace AIToolbox.Web.SchemaAdmin;

public enum MigrationState { Applied, Pending, ChangedAfterApplied }

public sealed record MigrationRow(int Version, string Name, MigrationState State, DateTime? AppliedUtc, MigrationNote? Note, string Sql);

public sealed record SchemaStatus(SchemaDefinition Definition, bool SchemaExists, IReadOnlyList<MigrationRow> Rows, IReadOnlyList<int> UnknownInDatabase, string? Error)
{
    public int PendingCount => Rows.Count(r => r.State == MigrationState.Pending);
    public int ChangedCount => Rows.Count(r => r.State == MigrationState.ChangedAfterApplied);
    public bool IsCurrent => Error is null && PendingCount == 0 && ChangedCount == 0 && UnknownInDatabase.Count == 0;
}

public sealed record ApplyResult(bool Success, IReadOnlyList<int> Applied, string Message);

/// <summary>
/// Compares each feature's embedded migration scripts with what its SchemaVersion table says has been applied, and applies the
/// pending ones on request through the same MigrationRunner a startup run uses (ordered, one transaction each, locked, checksummed).
/// </summary>
public sealed class SchemaStatusService(SqlConnectionFactory connections, IConfiguration configuration, ILogger<SchemaStatusService> logger)
{
    public async Task<IReadOnlyList<SchemaStatus>> GetAllAsync(CancellationToken ct)
    {
        var list = new List<SchemaStatus>();
        foreach (var definition in SchemaCatalog.All) list.Add(await GetAsync(definition, ct));
        return list;
    }

    public async Task<SchemaStatus> GetAsync(SchemaDefinition definition, CancellationToken ct)
    {
        var runner = definition.CreateRunner();
        var applied = new Dictionary<int, (string Checksum, DateTime AppliedUtc)>();
        var exists = false;
        try
        {
            await using var connection = await connections.OpenConnectionAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT CASE WHEN OBJECT_ID(@t, N'U') IS NULL THEN 0 ELSE 1 END;";
            command.Parameters.AddWithValue("@t", definition.SchemaName + ".SchemaVersion");
            exists = (int)(await command.ExecuteScalarAsync(ct))! == 1;

            if (exists)
            {
                await using var read = connection.CreateCommand();
                read.CommandText = $"SELECT Version, Checksum, AppliedUtc FROM {definition.SchemaName}.SchemaVersion;";
                await using var reader = await read.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) applied[reader.GetInt32(0)] = (reader.GetString(1).Trim(), reader.GetDateTime(2));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read the {Schema} migration status.", definition.SchemaName);
            return new SchemaStatus(definition, false, [], [], $"Could not read the database: {ex.Message}");
        }

        var rows = runner.Migrations.Select(m =>
        {
            definition.Notes.TryGetValue(m.Version, out var note);
            if (!applied.TryGetValue(m.Version, out var a)) return new MigrationRow(m.Version, m.Name, MigrationState.Pending, null, note, m.Sql);
            var state = string.Equals(a.Checksum, m.Checksum, StringComparison.OrdinalIgnoreCase) ? MigrationState.Applied : MigrationState.ChangedAfterApplied;
            return new MigrationRow(m.Version, m.Name, state, a.AppliedUtc, note, m.Sql);
        }).ToList();

        var known = runner.Migrations.Select(m => m.Version).ToHashSet();
        return new SchemaStatus(definition, exists, rows, applied.Keys.Where(v => !known.Contains(v)).Order().ToList(), null);
    }

    public async Task<ApplyResult> ApplyAsync(SchemaDefinition definition, string? requestedBy, CancellationToken ct)
    {
        if (!definition.ApplyAllowed) return new ApplyResult(false, [], definition.ApplyBlockedReason!);

        var connectionString = configuration.GetConnectionString("AITools")
            ?? throw new InvalidOperationException("Missing ConnectionStrings:AITools.");
        try
        {
            var result = await definition.CreateRunner().MigrateAsync(connectionString, ct);
            logger.LogInformation("{Schema} schema applied from the admin page by {User}: applied {Applied}; already applied {Already}.",
                definition.SchemaName, requestedBy, string.Join(", ", result.Applied), string.Join(", ", result.AlreadyApplied));
            return result.Applied.Count == 0
                ? new ApplyResult(true, [], $"{definition.Title}: nothing to apply, the database was already current.")
                : new ApplyResult(true, result.Applied, $"{definition.Title}: applied migration {string.Join(", ", result.Applied.Select(v => v.ToString("D4")))}.");
        }
        catch (MigrationTamperedException ex)
        {
            logger.LogError(ex, "{Schema} migration refused: an applied script was edited.", definition.SchemaName);
            return new ApplyResult(false, [], $"{ex.Message} Nothing was applied.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Applying the {Schema} schema from the admin page failed.", definition.SchemaName);
            var hint = ex is SqlException { Number: 262 or 2760 or 1088 or 15247 }
                ? " The site's SQL login needs permission to create schemas and tables (for example db_ddladmin) for this one step."
                : "";
            return new ApplyResult(false, [], $"{definition.Title}: applying failed and was rolled back: {ex.Message}{hint}");
        }
    }
}
