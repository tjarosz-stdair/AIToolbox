using System.Globalization;
using AIToolbox.Ductwork.Contracts;
using AIToolbox.Ductwork.Core.Jobs;
using Microsoft.Data.SqlClient;

namespace AIToolbox.Ductwork.Core.Counting;

public enum ProductSource { Manual, P21 }

/// <summary>A product a job's items are bought as. Today a person types it in; later it is looked up from the ERP, and a copy of what the ERP said stays on the row.</summary>
public sealed record JobProductRecord
{
    public long ProductId { get; init; }
    public Guid PublicId { get; init; }
    public long JobId { get; init; }
    public string? ItemCode { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    /// <summary>How much one pack holds, in <see cref="PackUnit"/>: 25 LF for a 25 ft bag, 1 EA for a boot sold singly.</summary>
    public decimal PackQuantity { get; init; }
    public QuantityUnit PackUnit { get; init; }
    public ProductSource Source { get; init; }
    public string? ExternalSnapshotJson { get; init; }
    public DateTime? ExternalSyncedUtc { get; init; }
    public bool IsActive { get; init; }
    public int Revision { get; init; }
    public required string CreatedBy { get; init; }
    public DateTime CreatedUtc { get; init; }
    public string? UpdatedBy { get; init; }
    public DateTime? UpdatedUtc { get; init; }
    /// <summary>How many items on the job use this product.</summary>
    public int ItemCount { get; init; }
}

public sealed record NewJobProduct
{
    public required string Name { get; init; }
    public string? ItemCode { get; init; }
    public string? Description { get; init; }
    public decimal PackQuantity { get; init; }
    public QuantityUnit PackUnit { get; init; }
    public ProductSource Source { get; init; } = ProductSource.Manual;
    public string? ExternalSnapshotJson { get; init; }
}

public sealed record JobProductEdit
{
    public string? Name { get; init; }
    public string? ItemCode { get; init; }
    public string? Description { get; init; }
    public decimal? PackQuantity { get; init; }
    public QuantityUnit? PackUnit { get; init; }
    public bool? IsActive { get; init; }
}

/// <summary>
/// Where a job's product list comes from. The list itself is always the job's own (a person picks from it and the job keeps it), so the day items are looked up
/// from the ERP, only <see cref="SearchAsync"/> changes: its candidates are copied into the job (Source P21, with a snapshot) instead of typed in. Until then the
/// manual catalog finds nothing and the screen asks for the details itself.
/// </summary>
public interface IProductCatalog
{
    /// <summary>Items the catalog knows that match the text. Empty for the manual catalog.</summary>
    Task<IReadOnlyList<ProductCandidate>> SearchAsync(string text, CancellationToken cancellationToken = default);
}

/// <summary>One item as an ERP describes it, ready to be copied into a job as a product.</summary>
public sealed record ProductCandidate(string ItemCode, string Name, string? Description, decimal PackQuantity, QuantityUnit PackUnit, string? SnapshotJson);

public sealed class ManualProductCatalog : IProductCatalog
{
    public Task<IReadOnlyList<ProductCandidate>> SearchAsync(string text, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ProductCandidate>>([]);
}

/// <summary>A job's product list. Every change needs the edit lock, is audited, and says which revision it was made against.</summary>
public sealed class JobProductRepository
{
    private const int MaxProductsPerJob = 1000;

    private const string Columns =
        "p.ProductId, p.PublicId, p.JobId, p.ItemCode, p.Name, p.Description, p.PackQuantity, p.PackUnit, p.Source, p.ExternalSnapshotJson, p.ExternalSyncedUtc, p.IsActive, p.Revision, " +
        "p.CreatedBy, p.CreatedUtc, p.UpdatedBy, p.UpdatedUtc, (SELECT COUNT(*) FROM ductwork.Entity e WHERE e.JobProductId = p.ProductId)";

    private readonly Func<CancellationToken, Task<SqlConnection>> _open;

    public JobProductRepository(Func<CancellationToken, Task<SqlConnection>> openConnection) => _open = openConnection;

    public async Task<IReadOnlyList<JobProductRecord>> ListByJobAsync(long jobId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _open(cancellationToken);
        return await ListAsync(connection, null, jobId, cancellationToken);
    }

    internal static async Task<IReadOnlyList<JobProductRecord>> ListAsync(SqlConnection connection, SqlTransaction? tx, long jobId, CancellationToken cancellationToken) =>
        await ReadAsync(connection, tx, "WHERE p.JobId = @j ORDER BY p.Name", cancellationToken, ("@j", jobId));

    public async Task<JobProductRecord?> GetAsync(long productId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _open(cancellationToken);
        return (await ReadAsync(connection, null, "WHERE p.ProductId = @id", cancellationToken, ("@id", productId))).SingleOrDefault();
    }

    public Task<JobProductRecord> CreateAsync(long jobId, NewJobProduct product, EditToken editToken, AuditContext context, CancellationToken cancellationToken = default) =>
        JobTxn.RunAsync(_open, jobId, context, cancellationToken, async t =>
        {
            t.RequireEditable();
            var (name, normalized) = Normalize(product.Name);
            ValidatePack(product.PackQuantity);
            if (product.Source == ProductSource.P21 && string.IsNullOrWhiteSpace(product.ItemCode)) throw new JobRuleViolationException("A product looked up from the ERP needs its item code.");
            if (await CountAsync(t, "WHERE JobId = @j", ("@j", jobId)) >= MaxProductsPerJob) throw new JobRuleViolationException($"A job can have at most {MaxProductsPerJob:N0} products.");
            if (await CountAsync(t, "WHERE JobId = @j AND NameNormalized = @n", ("@j", jobId), ("@n", normalized)) > 0)
                throw new JobRuleViolationException($"This job already has a product called \"{name}\".");

            var id = Convert.ToInt64(await ScalarAsync(t,
                """
                INSERT INTO ductwork.JobProduct (JobId, ItemCode, Name, NameNormalized, Description, PackQuantity, PackUnit, Source, ExternalSnapshotJson, ExternalSyncedUtc, CreatedBy)
                OUTPUT INSERTED.ProductId
                VALUES (@j, @code, @name, @norm, @desc, @qty, @unit, @src, @snap, @synced, @by);
                """,
                ("@j", jobId), ("@code", Clean(product.ItemCode, 100)), ("@name", name), ("@norm", normalized), ("@desc", Clean(product.Description, 400)), ("@qty", product.PackQuantity),
                ("@unit", product.PackUnit.ToString()), ("@src", product.Source.ToString()), ("@snap", product.Source == ProductSource.P21 ? product.ExternalSnapshotJson : null),
                ("@synced", product.Source == ProductSource.P21 ? DateTime.UtcNow : null), ("@by", JobRepository.Actor(context))), CultureInfo.InvariantCulture);

            var created = (await ReadAsync(t.Connection, t.Transaction, "WHERE p.ProductId = @id", t.Token, ("@id", id))).Single();
            await t.AuditAtCurrentVersionAsync(new AuditEntry("setup", "product.created", $"Added the product \"{name}\" ({created.PackQuantity:0.####} {created.PackUnit} per pack).", "JobProduct",
                created.PublicId.ToString("D"), null, Describe(created)));
            return created;
        }, editToken, requires: JobCapability.Edit);

    public Task<JobProductRecord> UpdateAsync(long productId, JobProductEdit edit, int expectedRevision, EditToken editToken, AuditContext context, CancellationToken cancellationToken = default) =>
        InProductAsync(productId, context, cancellationToken, editToken, async (t, current) =>
        {
            t.RequireEditable();
            if (current.Revision != expectedRevision) throw new EntityConflictException(expectedRevision, current.Revision);

            var name = current.Name;
            var normalized = Normalize(current.Name).Normalized;
            if (edit.Name is not null)
            {
                (name, normalized) = Normalize(edit.Name);
                if (normalized != Normalize(current.Name).Normalized && await CountAsync(t, "WHERE JobId = @j AND NameNormalized = @n", ("@j", current.JobId), ("@n", normalized)) > 0)
                    throw new JobRuleViolationException($"This job already has a product called \"{name}\".");
            }

            var quantity = edit.PackQuantity ?? current.PackQuantity;
            ValidatePack(quantity);
            var unit = edit.PackUnit ?? current.PackUnit;
            // A pack's unit decides which items can use it. Changing it under items that already use the product would leave them mismatched.
            if (unit != current.PackUnit && current.ItemCount > 0)
                throw new JobRuleViolationException($"{current.ItemCount} item(s) use this product and are counted in {current.PackUnit}. Add a new product instead of changing its unit.");

            await JobRepository.ExecAsync(t.Connection, t.Transaction,
                """
                UPDATE ductwork.JobProduct
                SET Name = @name, NameNormalized = @norm, ItemCode = @code, Description = @desc, PackQuantity = @qty, PackUnit = @unit, IsActive = @active,
                    Revision = Revision + 1, UpdatedBy = @by, UpdatedUtc = SYSUTCDATETIME()
                WHERE ProductId = @id AND Revision = @cur;
                """, t.Token,
                ("@name", name), ("@norm", normalized), ("@code", edit.ItemCode is null ? current.ItemCode : Clean(edit.ItemCode, 100)),
                ("@desc", edit.Description is null ? current.Description : Clean(edit.Description, 400)), ("@qty", quantity), ("@unit", unit.ToString()),
                ("@active", edit.IsActive ?? current.IsActive), ("@by", JobRepository.Actor(context)), ("@id", productId), ("@cur", current.Revision));

            var updated = (await ReadAsync(t.Connection, t.Transaction, "WHERE p.ProductId = @id", t.Token, ("@id", productId))).Single();
            await t.AuditAtCurrentVersionAsync(new AuditEntry("setup", "product.edited", $"Edited the product \"{current.Name}\".", "JobProduct", current.PublicId.ToString("D"), Describe(current), Describe(updated)));
            return updated;
        });

    // ------------------------------------------------------------------ helpers

    public static (string Display, string Normalized) Normalize(string? name)
    {
        var display = string.Join(' ', (name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (display.Length == 0) throw new JobRuleViolationException("A product needs a name.");
        if (display.Length > 200) display = display[..200];
        return (display, display.ToLowerInvariant());
    }

    private static void ValidatePack(decimal quantity)
    {
        if (quantity <= 0) throw new JobRuleViolationException("A pack must hold more than zero.");
        if (quantity > 1_000_000) throw new JobRuleViolationException("That pack size is not realistic.");
    }

    private static string? Clean(string? text, int max)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        return trimmed.Length > max ? trimmed[..max] : trimmed;
    }

    private static string Describe(JobProductRecord p) =>
        JobRepository.Json(new() { ["name"] = p.Name, ["itemCode"] = p.ItemCode, ["packQuantity"] = p.PackQuantity, ["packUnit"] = p.PackUnit.ToString(), ["active"] = p.IsActive });

    private async Task<T> InProductAsync<T>(long productId, AuditContext context, CancellationToken ct, EditToken editToken, Func<JobTxn, JobProductRecord, Task<T>> body)
    {
        var existing = await GetAsync(productId, ct) ?? throw new KeyNotFoundException($"Product {productId} does not exist.");
        return await JobTxn.RunAsync(_open, existing.JobId, context, ct, async t =>
        {
            var current = (await ReadAsync(t.Connection, t.Transaction, "WHERE p.ProductId = @id", t.Token, ("@id", productId))).SingleOrDefault()
                ?? throw new KeyNotFoundException($"Product {productId} no longer exists.");
            return await body(t, current);
        }, editToken, requires: JobCapability.Edit);
    }

    private static async Task<int> CountAsync(JobTxn t, string where, params (string Name, object? Value)[] args) =>
        Convert.ToInt32(await ScalarAsync(t, $"SELECT COUNT(*) FROM ductwork.JobProduct {where};", args), CultureInfo.InvariantCulture);

    private static async Task<object?> ScalarAsync(JobTxn t, string sql, params (string Name, object? Value)[] args)
    {
        await using var command = t.Connection.CreateCommand();
        command.Transaction = t.Transaction;
        command.CommandText = sql;
        foreach (var (name, value) in args) JobRepository.P(command, name, value);
        return await command.ExecuteScalarAsync(t.Token);
    }

    private static async Task<List<JobProductRecord>> ReadAsync(SqlConnection c, SqlTransaction? tx, string where, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        await using var command = c.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"SELECT {Columns} FROM ductwork.JobProduct p {where};";
        foreach (var (name, value) in args) JobRepository.P(command, name, value);
        var list = new List<JobProductRecord>();
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new JobProductRecord
            {
                ProductId = r.GetInt64(0), PublicId = r.GetGuid(1), JobId = r.GetInt64(2), ItemCode = r.IsDBNull(3) ? null : r.GetString(3), Name = r.GetString(4),
                Description = r.IsDBNull(5) ? null : r.GetString(5), PackQuantity = r.GetDecimal(6), PackUnit = Enum.Parse<QuantityUnit>(r.GetString(7)), Source = Enum.Parse<ProductSource>(r.GetString(8)),
                ExternalSnapshotJson = r.IsDBNull(9) ? null : r.GetString(9), ExternalSyncedUtc = r.IsDBNull(10) ? null : r.GetDateTime(10), IsActive = r.GetBoolean(11), Revision = r.GetInt32(12),
                CreatedBy = r.GetString(13), CreatedUtc = r.GetDateTime(14), UpdatedBy = r.IsDBNull(15) ? null : r.GetString(15), UpdatedUtc = r.IsDBNull(16) ? null : r.GetDateTime(16), ItemCount = r.GetInt32(17)
            });
        return list;
    }
}
