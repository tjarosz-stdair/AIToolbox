using AIToolbox.Web.Docs;
using Microsoft.Data.SqlClient;

namespace AIToolbox.Web.ArPayments;

public sealed record ImportRunClaim(long RunId);

public sealed record ImportRunSummary(
    long Id, string ProfileKey, string UserEmail, string InternetMessageId, string? PaymentReference, long? CustomerId,
    decimal? TotalAmount, int? InvoiceCount, string? DepositNumber, string? Approved, string DeliveryMode, string Status,
    string? HeaderFileName, string? DetailsFileName, string? ErrorDetail, DateTime CreatedUtc);

public sealed record PayerAlias(string AliasKey, long CustomerId, string? CustomerName);

/// <summary>All SQL for the AR payment import (schema arpay). Parameterized commands only; one short connection per call.</summary>
public sealed class ArPaymentRepository(DocsDb db)
{
    private const int UniqueViolation = 2601;
    private const int UniqueConstraintViolation = 2627;

    // ---------- profiles and defaults ----------

    private const string ProfileColumns =
        "ProfileKey, DisplayName, EmailDomains, CompanyId, McpSurface, DepositTemplate, DepositIndicator, DepositOverridable, " +
        "DeliveryMode, TestFolderPath, PickupFolderPath, AmountTolerance, AiProviderId, IsEnabled";

    private static ArProfile MapProfile(SqlDataReader r) => new(
        r.GetString(0), r.GetString(1),
        SplitDomains(r.GetString(2)),
        r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.GetString(6), r.GetBoolean(7),
        r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9), r.IsDBNull(10) ? null : r.GetString(10),
        r.GetDecimal(11), r.IsDBNull(12) ? null : r.GetInt32(12), r.GetBoolean(13));

    public static IReadOnlyList<string> SplitDomains(string csv) =>
        csv.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
           .Select(d => d.TrimStart('@').ToLowerInvariant()).Distinct().ToList();

    public Task<List<ArProfile>> GetProfilesAsync(CancellationToken ct) =>
        db.QueryAsync($"SELECT {ProfileColumns} FROM arpay.Profiles ORDER BY DisplayName;", MapProfile, ct);

    public async Task<ArProfile?> GetProfileAsync(string profileKey, CancellationToken ct) =>
        (await db.QueryAsync($"SELECT {ProfileColumns} FROM arpay.Profiles WHERE ProfileKey = @k;", MapProfile, ct, DocsDb.P("@k", profileKey))).FirstOrDefault();

    /// <summary>The profile whose EmailDomains contains the user's domain, or null. Domains are matched case-insensitively and exactly (no subdomain wildcards).</summary>
    public async Task<ArProfile?> GetProfileForEmailAsync(string email, CancellationToken ct)
    {
        var at = email.LastIndexOf('@');
        if (at < 0 || at == email.Length - 1) return null;
        var domain = email[(at + 1)..].Trim().ToLowerInvariant();
        return (await GetProfilesAsync(ct)).FirstOrDefault(p => p.EmailDomains.Contains(domain));
    }

    public async Task<Dictionary<string, FieldDefault>> GetDefaultsAsync(string profileKey, CancellationToken ct)
    {
        var rows = await db.QueryAsync(
            "SELECT FieldKey, FieldValue, UserOverridable FROM arpay.ProfileDefaults WHERE ProfileKey = @k;",
            r => (Key: r.GetString(0), Value: new FieldDefault(r.GetString(1), r.GetBoolean(2))), ct, DocsDb.P("@k", profileKey));
        return rows.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
    }

    // ---------- deposit sequence ----------

    /// <summary>
    /// Takes the next per-user, per-day sequence number. The UPDLOCK/HOLDLOCK update-then-insert is one atomic step, so two
    /// people (or one person double-clicking) can never be handed the same number, and a missing row is created race-safely.
    /// </summary>
    public async Task<int> AllocateDepositSequenceAsync(string profileKey, string userEmail, DateOnly date, CancellationToken ct)
    {
        const string sql = """
            SET XACT_ABORT ON;
            DECLARE @out TABLE (Seq INT);
            BEGIN TRAN;
            UPDATE arpay.DepositCounters WITH (UPDLOCK, HOLDLOCK)
               SET LastSeq = LastSeq + 1
            OUTPUT inserted.LastSeq INTO @out
             WHERE ProfileKey = @p AND UserEmail = @u AND CounterDate = @d;
            IF @@ROWCOUNT = 0
            BEGIN
                INSERT INTO arpay.DepositCounters (ProfileKey, UserEmail, CounterDate, LastSeq)
                OUTPUT inserted.LastSeq INTO @out
                VALUES (@p, @u, @d, 1);
            END;
            COMMIT;
            SELECT TOP (1) Seq FROM @out;
            """;
        return await db.ScalarAsync<int>(sql, ct, DocsDb.P("@p", profileKey), DocsDb.P("@u", userEmail.ToLowerInvariant()),
            DocsDb.P("@d", date.ToDateTime(TimeOnly.MinValue)));
    }

    /// <summary>The number the next allocation would hand out, for the preview. Reads only; never reserves.</summary>
    public async Task<int> PeekNextDepositSequenceAsync(string profileKey, string userEmail, DateOnly date, CancellationToken ct)
    {
        var last = await db.ScalarAsync<int?>(
            "SELECT LastSeq FROM arpay.DepositCounters WHERE ProfileKey = @p AND UserEmail = @u AND CounterDate = @d;", ct,
            DocsDb.P("@p", profileKey), DocsDb.P("@u", userEmail.ToLowerInvariant()), DocsDb.P("@d", date.ToDateTime(TimeOnly.MinValue)));
        return (last ?? 0) + 1;
    }

    // ---------- user prefs ----------

    public Task<string?> GetUserInitialsAsync(string userEmail, CancellationToken ct) =>
        db.ScalarAsync<string?>("SELECT Initials FROM arpay.UserPrefs WHERE UserEmail = @u;", ct, DocsDb.P("@u", userEmail.ToLowerInvariant()));

    public Task SetUserInitialsAsync(string userEmail, string? initials, CancellationToken ct) =>
        db.ExecuteAsync("""
            SET XACT_ABORT ON;
            BEGIN TRAN;
            UPDATE arpay.UserPrefs WITH (UPDLOCK, HOLDLOCK) SET Initials = @i, UpdatedUtc = SYSUTCDATETIME() WHERE UserEmail = @u;
            IF @@ROWCOUNT = 0 INSERT INTO arpay.UserPrefs (UserEmail, Initials) VALUES (@u, @i);
            COMMIT;
            """, ct, DocsDb.P("@u", userEmail.ToLowerInvariant()), DocsDb.P("@i", string.IsNullOrWhiteSpace(initials) ? null : initials.Trim()));

    // ---------- payer aliases ----------

    /// <summary>Lowercase letters and digits only, so "Korte Does-It All, Inc." and "KORTE DOES IT ALL INC" match.</summary>
    public static string NormalizeAlias(string? text) =>
        new string((text ?? "").ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    public async Task<PayerAlias?> FindAliasAsync(string profileKey, string? payerName, string? payerAccount, CancellationToken ct)
    {
        var keys = new[] { NormalizeAlias(payerAccount) is { Length: > 0 } a ? "acct:" + a : null,
                           NormalizeAlias(payerName) is { Length: > 0 } n ? "name:" + n : null }.Where(k => k is not null).ToArray();
        foreach (var key in keys)
        {
            var hit = (await db.QueryAsync(
                "SELECT AliasKey, CustomerId, CustomerName FROM arpay.PayerAliases WHERE ProfileKey = @p AND AliasKey = @k;",
                r => new PayerAlias(r.GetString(0), r.GetInt64(1), r.IsDBNull(2) ? null : r.GetString(2)), ct,
                DocsDb.P("@p", profileKey), DocsDb.P("@k", key))).FirstOrDefault();
            if (hit is not null) return hit;
        }
        return null;
    }

    /// <summary>Remembers (or re-confirms) that this payer name/account is this customer. Called only after delivery, when a person has confirmed the match.</summary>
    public async Task SaveAliasesAsync(string profileKey, string? payerName, string? payerAccount, long customerId, string? customerName, string confirmedBy, CancellationToken ct)
    {
        foreach (var key in new[] { NormalizeAlias(payerAccount) is { Length: > 0 } a ? "acct:" + a : null,
                                    NormalizeAlias(payerName) is { Length: > 0 } n ? "name:" + n : null })
        {
            if (key is null) continue;
            await db.ExecuteAsync("""
                SET XACT_ABORT ON;
                BEGIN TRAN;
                UPDATE arpay.PayerAliases WITH (UPDLOCK, HOLDLOCK)
                   SET CustomerId = @c, CustomerName = @cn, ConfirmedBy = @by, TimesUsed = TimesUsed + 1, LastUsedUtc = SYSUTCDATETIME()
                 WHERE ProfileKey = @p AND AliasKey = @k;
                IF @@ROWCOUNT = 0
                    INSERT INTO arpay.PayerAliases (ProfileKey, AliasKey, CustomerId, CustomerName, ConfirmedBy) VALUES (@p, @k, @c, @cn, @by);
                COMMIT;
                """, ct, DocsDb.P("@p", profileKey), DocsDb.P("@k", key), DocsDb.P("@c", customerId),
                DocsDb.P("@cn", customerName), DocsDb.P("@by", confirmedBy.ToLowerInvariant()));
        }
    }

    // ---------- import runs (audit + duplicate guard) ----------

    /// <summary>
    /// Claims the email: inserts a Pending run, or returns null when a live (Pending/Delivered) run already exists for this
    /// message in this profile. The filtered unique index makes the claim atomic across people and double-clicks.
    /// </summary>
    public async Task<ImportRunClaim?> TryClaimRunAsync(string profileKey, string userEmail, string internetMessageId, string? paymentReference,
        long? customerId, decimal? total, int? invoiceCount, string? depositNumber, string? approved, string deliveryMode, string? extractedJson, CancellationToken ct)
    {
        try
        {
            var id = await db.ScalarAsync<long>("""
                INSERT INTO arpay.ImportRuns (ProfileKey, UserEmail, InternetMessageId, PaymentReference, CustomerId, TotalAmount, InvoiceCount,
                                              DepositNumber, Approved, DeliveryMode, ExtractedJson)
                OUTPUT inserted.Id
                VALUES (@p, @u, @m, @ref, @c, @t, @n, @d, @a, @mode, @x);
                """, ct,
                DocsDb.P("@p", profileKey), DocsDb.P("@u", userEmail.ToLowerInvariant()), DocsDb.P("@m", internetMessageId),
                DocsDb.P("@ref", paymentReference), DocsDb.P("@c", customerId), DocsDb.P("@t", total), DocsDb.P("@n", invoiceCount),
                DocsDb.P("@d", depositNumber), DocsDb.P("@a", approved), DocsDb.P("@mode", deliveryMode), DocsDb.Text("@x", extractedJson));
            return new ImportRunClaim(id);
        }
        catch (SqlException ex) when (ex.Number is UniqueViolation or UniqueConstraintViolation)
        {
            return null;
        }
    }

    public Task CompleteRunAsync(long runId, string headerFileName, string detailsFileName, string headerSha, string detailsSha, string? finalValuesJson, CancellationToken ct) =>
        db.ExecuteAsync("""
            UPDATE arpay.ImportRuns
               SET Status = N'Delivered', HeaderFileName = @hf, DetailsFileName = @df, HeaderSha256 = @hs, DetailsSha256 = @ds,
                   FinalValuesJson = @fv, UpdatedUtc = SYSUTCDATETIME()
             WHERE Id = @id AND Status = N'Pending';
            """, ct, DocsDb.P("@id", runId), DocsDb.P("@hf", headerFileName), DocsDb.P("@df", detailsFileName),
            DocsDb.P("@hs", headerSha), DocsDb.P("@ds", detailsSha), DocsDb.Text("@fv", finalValuesJson));

    /// <summary>Releases the email so it can be tried again: nothing usable was produced.</summary>
    public Task FailRunAsync(long runId, string error, CancellationToken ct) =>
        db.ExecuteAsync("""
            UPDATE arpay.ImportRuns
               SET Status = N'Failed', ErrorDetail = LEFT(@e, 2000), UpdatedUtc = SYSUTCDATETIME()
             WHERE Id = @id AND Status = N'Pending';
            """, ct, DocsDb.P("@id", runId), DocsDb.P("@e", error));

    /// <summary>An administrator releases a delivered run (for example the file was never imported) so the email can be processed again. The row stays for audit.</summary>
    public async Task<bool> VoidRunAsync(long runId, string adminEmail, string reason, CancellationToken ct) =>
        await db.ExecuteAsync("""
            UPDATE arpay.ImportRuns
               SET Status = N'Voided', VoidedBy = @by, VoidReason = LEFT(@r, 500), UpdatedUtc = SYSUTCDATETIME()
             WHERE Id = @id AND Status IN (N'Pending', N'Delivered');
            """, ct, DocsDb.P("@id", runId), DocsDb.P("@by", adminEmail.ToLowerInvariant()), DocsDb.P("@r", reason)) > 0;

    /// <summary>Earlier live runs with the same payment reference (any email), so the screen can warn about a re-sent remittance.</summary>
    public Task<List<ImportRunSummary>> FindLiveRunsByReferenceAsync(string profileKey, string paymentReference, CancellationToken ct) =>
        db.QueryAsync($"{RunSelect} WHERE ProfileKey = @p AND PaymentReference = @r AND Status IN (N'Pending', N'Delivered') ORDER BY Id DESC;",
            MapRun, ct, DocsDb.P("@p", profileKey), DocsDb.P("@r", paymentReference));

    public Task<List<ImportRunSummary>> GetRecentRunsAsync(int top, CancellationToken ct) =>
        db.QueryAsync($"{RunSelect.Replace("SELECT ", $"SELECT TOP ({Math.Clamp(top, 1, 500)}) ")} ORDER BY Id DESC;", MapRun, ct);

    private const string RunSelect =
        "SELECT Id, ProfileKey, UserEmail, InternetMessageId, PaymentReference, CustomerId, TotalAmount, InvoiceCount, DepositNumber, Approved, " +
        "DeliveryMode, Status, HeaderFileName, DetailsFileName, ErrorDetail, CreatedUtc FROM arpay.ImportRuns";

    private static ImportRunSummary MapRun(SqlDataReader r) => new(
        r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
        r.IsDBNull(5) ? null : r.GetInt64(5), r.IsDBNull(6) ? null : r.GetDecimal(6), r.IsDBNull(7) ? null : r.GetInt32(7),
        r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9), r.GetString(10), r.GetString(11),
        r.IsDBNull(12) ? null : r.GetString(12), r.IsDBNull(13) ? null : r.GetString(13), r.IsDBNull(14) ? null : r.GetString(14), r.GetDateTime(15));
}
