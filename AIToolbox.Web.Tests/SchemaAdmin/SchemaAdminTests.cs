using AIToolbox.Web.ArPayments;
using AIToolbox.Web.Configuration;
using AIToolbox.Web.Data;
using AIToolbox.Web.SchemaAdmin;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AIToolbox.Web.Tests.SchemaAdmin;

public class SchemaCatalogTests
{
    [Fact]
    public void Every_migration_script_has_a_note_and_every_note_has_a_script()
    {
        foreach (var def in SchemaCatalog.All)
        {
            var scripts = def.CreateRunner().Migrations.Select(m => m.Version).Order().ToList();
            Assert.True(scripts.Count > 0, $"{def.Key} has no embedded migrations.");
            Assert.Equal(scripts, def.Notes.Keys.Order().ToList());
            Assert.All(def.Notes.Values, n => { Assert.False(string.IsNullOrWhiteSpace(n.Summary)); Assert.False(string.IsNullOrWhiteSpace(n.Why)); });
        }
    }

    [Fact]
    public void Catalog_keys_and_schema_names_are_unique_and_find_is_case_insensitive()
    {
        Assert.Equal(SchemaCatalog.All.Count, SchemaCatalog.All.Select(s => s.Key).Distinct().Count());
        Assert.Equal(SchemaCatalog.All.Count, SchemaCatalog.All.Select(s => s.SchemaName).Distinct().Count());
        Assert.NotNull(SchemaCatalog.Find("ARPAYMENTS"));
        Assert.Null(SchemaCatalog.Find("nope"));
    }

    [Fact]
    public void Ductwork_cannot_be_applied_from_the_button()
    {
        Assert.False(SchemaCatalog.Find("ductwork")!.ApplyAllowed);
        Assert.True(SchemaCatalog.Find("arpayments")!.ApplyAllowed);
        Assert.True(SchemaCatalog.Find("docs")!.ApplyAllowed);
    }
}

public sealed class SchemaStatusIntegrationTests : IAsyncLifetime
{
    private const string DefaultServer = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true;";
    private readonly string _server = Environment.GetEnvironmentVariable("AITOOLBOX_TEST_SQL") ?? DefaultServer;
    private readonly string _database = "AIToolboxSchemaTest_" + Guid.NewGuid().ToString("N");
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

    private IConfiguration Config() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:AITools"] = ConnectionString }).Build();

    private SqlConnectionFactory Factory() => new(Config());

    private SchemaStatusService Service() => new(Factory(), Config(), NullLogger<SchemaStatusService>.Instance);

    private async Task ExecAsync(string sql)
    {
        await using var c = new SqlConnection(ConnectionString);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Before_applying_everything_is_pending_and_the_schema_does_not_exist()
    {
        var s = await Service().GetAsync(SchemaCatalog.Find("arpayments")!, _ct);
        Assert.Null(s.Error);
        Assert.False(s.SchemaExists);
        Assert.Equal(1, s.PendingCount);
        Assert.False(s.IsCurrent);
        Assert.All(s.Rows, r => Assert.NotNull(r.Note));
    }

    [Fact]
    public async Task Applying_creates_the_schema_once_and_a_second_press_is_a_harmless_no_op()
    {
        var def = SchemaCatalog.Find("arpayments")!;
        var first = await Service().ApplyAsync(def, "admin@example.com", _ct);
        Assert.True(first.Success);
        Assert.Equal([1], first.Applied);

        var s = await Service().GetAsync(def, _ct);
        Assert.True(s.IsCurrent);
        Assert.True(s.SchemaExists);
        Assert.NotNull(s.Rows[0].AppliedUtc);

        var second = await Service().ApplyAsync(def, "admin@example.com", _ct);
        Assert.True(second.Success);
        Assert.Empty(second.Applied);
    }

    [Fact]
    public async Task An_edited_script_is_reported_and_refused()
    {
        var def = SchemaCatalog.Find("arpayments")!;
        await Service().ApplyAsync(def, null, _ct);
        await ExecAsync("UPDATE arpay.SchemaVersion SET Checksum = REPLICATE('0', 64) WHERE Version = 1;");

        var s = await Service().GetAsync(def, _ct);
        Assert.Equal(1, s.ChangedCount);
        Assert.Equal(MigrationState.ChangedAfterApplied, s.Rows[0].State);

        var result = await Service().ApplyAsync(def, null, _ct);
        Assert.False(result.Success);
        Assert.Contains("changed after it was applied", result.Message);
    }

    [Fact]
    public async Task A_migration_recorded_in_the_database_but_unknown_to_the_app_is_flagged()
    {
        var def = SchemaCatalog.Find("arpayments")!;
        await Service().ApplyAsync(def, null, _ct);
        await ExecAsync("INSERT INTO arpay.SchemaVersion (Version, Name, Checksum) VALUES (99, N'future', REPLICATE('a', 64));");

        var s = await Service().GetAsync(def, _ct);
        Assert.Equal([99], s.UnknownInDatabase);
        Assert.False(s.IsCurrent);
    }

    [Fact]
    public async Task A_blocked_schema_is_never_applied()
    {
        var result = await Service().ApplyAsync(SchemaCatalog.Find("ductwork")!, null, _ct);
        Assert.False(result.Success);
        Assert.Contains("evalcli", result.Message);
        Assert.False((await Service().GetAsync(SchemaCatalog.Find("ductwork")!, _ct)).SchemaExists);
    }

    [Fact]
    public async Task All_schemas_report_status_together()
    {
        var all = await Service().GetAllAsync(_ct);
        Assert.Equal(SchemaCatalog.All.Count, all.Count);
        Assert.All(all, s => Assert.Null(s.Error));
    }
}
