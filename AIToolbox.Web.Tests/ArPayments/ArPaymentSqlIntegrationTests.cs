using AIToolbox.Web.ArPayments;
using AIToolbox.Web.Configuration;
using AIToolbox.Web.Data;
using AIToolbox.Web.Docs;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AIToolbox.Web.Tests.ArPayments;

/// <summary>
/// Applies the real startup schema and the real arpay migration to a throwaway LocalDB database (or the server in
/// AITOOLBOX_TEST_SQL), then runs every repository statement, including the concurrency-sensitive ones.
/// </summary>
public sealed class ArPaymentSqlIntegrationTests : IAsyncLifetime
{
    private const string DefaultServer = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true;";

    private readonly string _server = Environment.GetEnvironmentVariable("AITOOLBOX_TEST_SQL") ?? DefaultServer;
    private readonly string _database = "AIToolboxArPayTest_" + Guid.NewGuid().ToString("N");
    private readonly CancellationToken _ct = CancellationToken.None;

    private string ConnectionString => new SqlConnectionStringBuilder(_server) { InitialCatalog = _database }.ConnectionString;

    public async Task InitializeAsync()
    {
        await using (var master = new SqlConnection(_server))
        {
            await master.OpenAsync();
            await using var create = master.CreateCommand();
            create.CommandText = $"CREATE DATABASE [{_database}];";
            await create.ExecuteNonQueryAsync();
        }

        await new DatabaseInitializer(Factory(), Options.Create(new MicrosoftEntraOptions()), NullLogger<DatabaseInitializer>.Instance).InitializeAsync();
        await ArPaymentsMigrationService.CreateRunner().MigrateAsync(ConnectionString);
    }

    public async Task DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await using var master = new SqlConnection(_server);
        await master.OpenAsync();
        await using var drop = master.CreateCommand();
        drop.CommandText = $"ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}];";
        await drop.ExecuteNonQueryAsync();
    }

    private SqlConnectionFactory Factory() => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:AITools"] = ConnectionString })
        .Build());

    private ArPaymentRepository Repo() => new(new DocsDb(Factory()));

    private async Task<T?> ScalarAsync<T>(string sql)
    {
        await using var c = new SqlConnection(ConnectionString);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        var v = await cmd.ExecuteScalarAsync();
        return v is null or DBNull ? default : (T)Convert.ChangeType(v, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
    }

    [Fact]
    public async Task Migration_is_idempotent_and_seeds_the_tool_and_two_disabled_profiles()
    {
        var again = await ArPaymentsMigrationService.CreateRunner().MigrateAsync(ConnectionString);
        Assert.Empty(again.Applied);
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.ToolDefinitions WHERE ToolKey = N'ArPaymentImport' AND IsEnabled = 0"));

        var profiles = await Repo().GetProfilesAsync(_ct);
        Assert.Equal(["kochair", "stdair"], profiles.Select(p => p.ProfileKey).Order());
        Assert.All(profiles, p => { Assert.False(p.IsEnabled); Assert.Equal("Disabled", p.DeliveryMode); Assert.Equal("AIAR", p.DepositIndicator); });
    }

    [Theory]
    [InlineData("tj@stdair.com", "stdair")]
    [InlineData("TJ@STDAIR.COM", "stdair")]
    [InlineData("a.b@kochair.com", "kochair")]
    public async Task Profile_is_chosen_by_the_users_email_domain(string email, string expected) =>
        Assert.Equal(expected, (await Repo().GetProfileForEmailAsync(email, _ct))!.ProfileKey);

    [Theory]
    [InlineData("someone@gmail.com")]
    [InlineData("someone@evil.stdair.com")]
    [InlineData("someone@stdair.com.evil.io")]
    [InlineData("no-at-sign")]
    [InlineData("trailing@")]
    public async Task Unknown_or_lookalike_domains_get_no_profile(string email) =>
        Assert.Null(await Repo().GetProfileForEmailAsync(email, _ct));

    [Fact]
    public async Task Seeded_defaults_have_bank_overridable_and_accounts_locked_and_approved_N()
    {
        var d = await Repo().GetDefaultsAsync("stdair", _ct);
        Assert.Equal(ArFieldKeys.All.Count, d.Count);
        Assert.True(d[ArFieldKeys.BankNumber].UserOverridable);
        Assert.False(d[ArFieldKeys.GlBankAccountNumber].UserOverridable);
        Assert.Equal("N", d[ArFieldKeys.Approved].Value);
        Assert.Equal("8", d[ArFieldKeys.PaymentTypeId].Value);
    }

    [Fact]
    public async Task Deposit_sequence_counts_up_per_user_and_resets_each_day()
    {
        var repo = Repo();
        var day1 = new DateOnly(2026, 12, 18);
        Assert.Equal(1, await repo.PeekNextDepositSequenceAsync("stdair", "tj@stdair.com", day1, _ct));
        Assert.Equal(1, await repo.AllocateDepositSequenceAsync("stdair", "tj@stdair.com", day1, _ct));
        Assert.Equal(2, await repo.AllocateDepositSequenceAsync("stdair", "TJ@stdair.com", day1, _ct));   // email case does not matter
        Assert.Equal(3, await repo.PeekNextDepositSequenceAsync("stdair", "tj@stdair.com", day1, _ct));   // peek never reserves
        Assert.Equal(3, await repo.PeekNextDepositSequenceAsync("stdair", "tj@stdair.com", day1, _ct));

        Assert.Equal(1, await repo.AllocateDepositSequenceAsync("stdair", "other@stdair.com", day1, _ct));            // another user starts at 1
        Assert.Equal(1, await repo.AllocateDepositSequenceAsync("stdair", "tj@stdair.com", day1.AddDays(1), _ct));     // next day resets
    }

    [Fact]
    public async Task Concurrent_deposit_allocations_never_hand_out_the_same_number()
    {
        var repo = Repo();
        var day = new DateOnly(2026, 12, 18);
        var numbers = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => repo.AllocateDepositSequenceAsync("stdair", "race@stdair.com", day, _ct)));
        Assert.Equal(Enumerable.Range(1, 30), numbers.Order());
    }

    [Fact]
    public async Task Only_one_live_run_per_email_and_a_voided_run_can_be_retried()
    {
        var repo = Repo();
        var first = await repo.TryClaimRunAsync("stdair", "a@stdair.com", "<msg-1@x>", "REF1", 100, 30m, 2, "AIAR-A-261218-1", "N", "TestFolder", "{}", _ct);
        Assert.NotNull(first);
        Assert.Null(await repo.TryClaimRunAsync("stdair", "b@stdair.com", "<msg-1@x>", "REF1", 100, 30m, 2, "AIAR-B-261218-1", "N", "TestFolder", "{}", _ct));   // second person, same email

        // Same message id in the other company is a different email world and is allowed.
        Assert.NotNull(await repo.TryClaimRunAsync("kochair", "c@kochair.com", "<msg-1@x>", "REF1", 100, 30m, 2, "d", "N", "TestFolder", null, _ct));

        await repo.CompleteRunAsync(first!.RunId, "h.txt", "d.txt", new string('a', 64), new string('b', 64), "{}", _ct);
        Assert.Null(await repo.TryClaimRunAsync("stdair", "a@stdair.com", "<msg-1@x>", "REF1", 100, 30m, 2, "x", "N", "TestFolder", null, _ct));   // delivered still blocks

        Assert.Single(await repo.FindLiveRunsByReferenceAsync("stdair", "REF1", _ct));

        Assert.True(await repo.VoidRunAsync(first.RunId, "admin@stdair.com", "file never imported", _ct));
        Assert.NotNull(await repo.TryClaimRunAsync("stdair", "a@stdair.com", "<msg-1@x>", "REF1", 100, 30m, 2, "AIAR-A-261218-2", "N", "TestFolder", null, _ct));
        Assert.Contains(await repo.GetRecentRunsAsync(50, _ct), r => r.Id == first.RunId && r.Status == "Voided");
    }

    [Fact]
    public async Task A_failed_run_releases_the_email()
    {
        var repo = Repo();
        var claim = await repo.TryClaimRunAsync("stdair", "a@stdair.com", "<msg-2@x>", null, null, null, null, null, null, "Disabled", null, _ct);
        Assert.NotNull(claim);
        await repo.FailRunAsync(claim!.RunId, "share unreachable", _ct);
        Assert.NotNull(await repo.TryClaimRunAsync("stdair", "a@stdair.com", "<msg-2@x>", null, null, null, null, null, null, "Disabled", null, _ct));
    }

    [Fact]
    public async Task Simultaneous_claims_of_one_email_produce_exactly_one_winner()
    {
        var repo = Repo();
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(i =>
            repo.TryClaimRunAsync("stdair", $"u{i}@stdair.com", "<msg-3@x>", null, null, null, null, null, null, "Disabled", null, _ct)));
        Assert.Equal(1, results.Count(r => r is not null));
    }

    [Fact]
    public async Task Aliases_resolve_by_normalized_name_or_account_and_update_on_reconfirmation()
    {
        var repo = Repo();
        Assert.Null(await repo.FindAliasAsync("stdair", "Acme Co.", "123", _ct));

        await repo.SaveAliasesAsync("stdair", "Acme Co.", "123", 555, "ACME CO", "ar@stdair.com", _ct);
        Assert.Equal(555, (await repo.FindAliasAsync("stdair", "ACME, CO", null, _ct))!.CustomerId);   // name only, punctuation/case ignored
        Assert.Equal(555, (await repo.FindAliasAsync("stdair", null, " 123 ", _ct))!.CustomerId);       // account only
        Assert.Null(await repo.FindAliasAsync("kochair", "Acme Co.", "123", _ct));                      // aliases are per profile

        await repo.SaveAliasesAsync("stdair", "Acme Co.", null, 777, "ACME CORP", "ar@stdair.com", _ct);   // corrected match wins
        Assert.Equal(777, (await repo.FindAliasAsync("stdair", "Acme Co.", null, _ct))!.CustomerId);
    }

    [Fact]
    public async Task User_initials_round_trip()
    {
        var repo = Repo();
        Assert.Null(await repo.GetUserInitialsAsync("tj@stdair.com", _ct));
        await repo.SetUserInitialsAsync("tj@stdair.com", "TJ", _ct);
        await repo.SetUserInitialsAsync("TJ@stdair.com", "TZ", _ct);
        Assert.Equal("TZ", await repo.GetUserInitialsAsync("tj@stdair.com", _ct));
    }

    [Fact]
    public async Task Everything_the_app_needs_works_with_only_schema_level_DML_grants()
    {
        // What the deployment runbook grants the app's database user. If a statement here needs more, the grant text must change too.
        const string grants = "SELECT, INSERT, UPDATE, DELETE ON SCHEMA::arpay";
        await using var admin = new SqlConnection(new SqlConnectionStringBuilder(ConnectionString) { Pooling = false }.ConnectionString);
        await admin.OpenAsync();
        await using (var setup = admin.CreateCommand())
        {
            setup.CommandText = $"CREATE USER arpay_app_test WITHOUT LOGIN; GRANT {grants} TO arpay_app_test; GRANT SELECT ON dbo.ToolDefinitions TO arpay_app_test; EXECUTE AS USER = 'arpay_app_test';";
            await setup.ExecuteNonQueryAsync();
        }

        await using var cmd = admin.CreateCommand();
        cmd.CommandText = """
            SET XACT_ABORT ON;
            DECLARE @out TABLE (Seq INT);
            BEGIN TRAN;
            UPDATE arpay.DepositCounters WITH (UPDLOCK, HOLDLOCK) SET LastSeq = LastSeq + 1 OUTPUT inserted.LastSeq INTO @out WHERE ProfileKey = N'stdair' AND UserEmail = N'x' AND CounterDate = '2026-12-18';
            IF @@ROWCOUNT = 0 INSERT INTO arpay.DepositCounters (ProfileKey, UserEmail, CounterDate, LastSeq) OUTPUT inserted.LastSeq INTO @out VALUES (N'stdair', N'x', '2026-12-18', 1);
            COMMIT;
            INSERT INTO arpay.ImportRuns (ProfileKey, UserEmail, InternetMessageId, DeliveryMode) VALUES (N'stdair', N'x', N'm', N'Disabled');
            UPDATE arpay.ImportRuns SET Status = N'Delivered' WHERE InternetMessageId = N'm';
            INSERT INTO arpay.PayerAliases (ProfileKey, AliasKey, CustomerId, ConfirmedBy) VALUES (N'stdair', N'name:x', 1, N'x');
            INSERT INTO arpay.UserPrefs (UserEmail, Initials) VALUES (N'x', N'X');
            UPDATE arpay.ProfileDefaults SET FieldValue = N'3' WHERE ProfileKey = N'stdair' AND FieldKey = N'BankNumber';
            SELECT COUNT(*) FROM arpay.Profiles;
            SELECT COUNT(*) FROM dbo.ToolDefinitions WHERE ToolKey = N'ArPaymentImport';
            """;
        await cmd.ExecuteNonQueryAsync();   // would throw a permission error if a grant were missing
    }
}
