using AIToolbox.Web.Configuration;
using AIToolbox.Web.Data;
using AIToolbox.Web.Docs;
using AIToolbox.Web.Ductwork;
using AIToolbox.Web.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AIToolbox.Web.Tests.Docs;

/// <summary>
/// Applies the real startup schema and the docs migrations to a throwaway LocalDB database (or the server in AITOOLBOX_TEST_SQL),
/// then runs every repository statement the sync, chat and admin pages use, so SQL mistakes show up here rather than in production.
/// </summary>
public sealed class DocsSqlIntegrationTests : IAsyncLifetime
{
    private const string DefaultServer = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true;";

    private readonly string _server = Environment.GetEnvironmentVariable("AITOOLBOX_TEST_SQL") ?? DefaultServer;
    private readonly string _database = "AIToolboxDocsTest_" + Guid.NewGuid().ToString("N");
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

    private Task MigrateDocsAsync() => DocsMigrationService.CreateRunner().MigrateAsync(ConnectionString);

    private DocsStatusChecks StatusChecks()
    {
        var docsDb = new DocsDb(Factory());
        var resources = new DocsResources(new ExternalResourceRepository(Factory()), new DataProtectionSecretProtector(new EphemeralDataProtectionProvider()));
        return new DocsStatusChecks(docsDb, new DocsRepository(docsDb), resources, new PlatformRepository(Factory()), Options.Create(new DocsOptions()));
    }

    [Fact]
    public async Task StatusChecks_WithoutSchema_ExplainInsteadOfThrowing()
    {
        var report = await StatusChecks().RunAsync(_ct);

        Assert.False(report.SchemaReady);
        Assert.Equal(CheckLevel.Problem, report.Overall);
        Assert.Contains(report.Checks, c => c.Id == "schema" && c.Level == CheckLevel.Problem && c.Fix!.Contains("Apply database schema"));
        Assert.Equal(4, report.Checks.Count(c => c.Id.StartsWith("resource.") && c.Level == CheckLevel.Problem));
        Assert.DoesNotContain(report.Checks, c => c.Id.EndsWith(".unavailable"));
    }

    [Fact]
    public async Task StatusChecks_AfterSchema_ReportKnowledgeBaseSetup()
    {
        await MigrateDocsAsync();
        var report = await StatusChecks().RunAsync(_ct);

        Assert.True(report.SchemaReady);
        Assert.Contains(report.Checks, c => c.Id == "schema" && c.Level == CheckLevel.Ok);
        Assert.Contains(report.Checks, c => c.Id == "kb.controls.enabled" && c.Level == CheckLevel.Warning);
        Assert.Contains(report.Checks, c => c.Id == "kb.controls.tool" && c.Detail.Contains("no AI provider") && c.Detail.Contains("nobody is granted"));
        Assert.DoesNotContain(report.Checks, c => c.Id.EndsWith(".unavailable"));
    }

    public async Task DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await using var master = new SqlConnection(_server);
        await master.OpenAsync();
        await using var drop = master.CreateCommand();
        drop.CommandText = $"IF DB_ID('{_database}') IS NOT NULL BEGIN ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}]; END";
        await drop.ExecuteNonQueryAsync();
    }

    private SqlConnectionFactory Factory() => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:AITools"] = ConnectionString })
        .Build());

    private DocsRepository Repository() => new(new DocsDb(Factory()));

    private DocsTraceRepository Traces() => new(new DocsDb(Factory()));

    [Fact]
    public async Task Migration_IsIdempotent_AndSeedsControlsKnowledgeBaseAndTool()
    {
        await MigrateDocsAsync();
        var again = await DocsMigrationService.CreateRunner().MigrateAsync(ConnectionString);
        Assert.Empty(again.Applied);

        var kb = Assert.Single(await Repository().GetKnowledgeBasesAsync(_ct));
        Assert.Equal("controls", kb.KbKey);
        Assert.Equal("DocsChat:Controls", kb.ToolKey);
        Assert.False(kb.IsEnabled);
        Assert.NotNull(await Repository().GetSyncStateAsync("controls", _ct));

        var tool = await new PlatformRepository(Factory()).GetToolAsync("DocsChat:Controls", _ct);
        Assert.NotNull(tool);
        Assert.False(tool.IsEnabled);
    }

    [Fact]
    public async Task KnowledgeBase_LocationChange_ClearsResolvedIdsAndDelta()
    {
        await MigrateDocsAsync();
        var repo = Repository();
        await repo.SaveResolvedLocationAsync("controls", new DriveLocation("site", "drive", "folder"), _ct);
        await repo.SaveDeltaAsync("controls", "https://delta", "{}", _ct);

        var kb = (await repo.GetKnowledgeBaseAsync("controls", _ct))!;
        Assert.Equal("drive", kb.DriveId);

        kb.FolderPath = "Somewhere Else";
        await repo.SaveKnowledgeBaseAsync(kb, _ct);

        var after = (await repo.GetKnowledgeBaseAsync("controls", _ct))!;
        Assert.Null(after.DriveId);
        Assert.Null((await repo.GetSyncStateAsync("controls", _ct))!.DeltaLink);

        kb.KbKey = "techsupport";
        kb.ToolKey = "DocsChat:Techsupport";
        await repo.SaveKnowledgeBaseAsync(kb, _ct);
        Assert.Equal(2, (await repo.GetKnowledgeBasesAsync(_ct)).Count);
        Assert.NotNull(await repo.GetSyncStateAsync("techsupport", _ct));
    }

    [Fact]
    public async Task Sync_Claim_IsExclusive_UntilCompleted_AndRequestsAreCleared()
    {
        await MigrateDocsAsync();
        var repo = Repository();
        await repo.RequestSyncAsync("controls", full: true, _ct);
        Assert.True((await repo.GetSyncStateAsync("controls", _ct))!.FullResyncRequested);

        Assert.True(await repo.TryClaimSyncAsync("controls", TimeSpan.FromMinutes(30), _ct));
        Assert.False(await repo.TryClaimSyncAsync("controls", TimeSpan.FromMinutes(30), _ct));
        await repo.HeartbeatSyncAsync("controls", _ct);
        await repo.CompleteSyncAsync("controls", "Succeeded", _ct);

        var state = (await repo.GetSyncStateAsync("controls", _ct))!;
        Assert.Equal("Succeeded", state.LastSyncStatus);
        Assert.True(await repo.TryClaimSyncAsync("controls", TimeSpan.FromMinutes(30), _ct));
    }

    [Fact]
    public async Task Documents_IndexAndReindex_StoreContentChunksAndCounts()
    {
        await MigrateDocsAsync();
        var repo = Repository();
        var doc = new DocsDocument
        {
            KbKey = "controls", DriveItemId = "item1", ParentItemId = "folder", FileName = "TV-UCXP683T.pdf",
            FolderPath = "Controls Manuals", WebUrl = "https://x/TV-UCXP683T.pdf", ETag = "c1", SizeBytes = 1000
        };
        doc.Id = await repo.UpsertDocumentAsync(doc, _ct);
        Assert.Equal(doc.Id, await repo.UpsertDocumentAsync(doc, _ct));

        var work = await repo.GetWorkAsync("controls", 3, _ct);
        Assert.Contains(work, d => d.Id == doc.Id);

        doc.PageCount = 2; doc.ChunkCount = 2; doc.ModelNumbers = "TV-UCXP683T TVUCXP683T"; doc.IndexedETag = "c1"; doc.Title = "Data sheet";
        PageSpan[] pages = [new(1, 0, 10), new(2, 10, 10)];
        StoredChunk[] chunks =
        [
            new() { ChunkId = $"controls-{doc.Id}-0000", DocumentId = doc.Id, KbKey = "controls", Ordinal = 0, PageStart = 1, PageEnd = 1, Content = "first", ContentHash = "h0", TokenEstimate = 2 },
            new() { ChunkId = $"controls-{doc.Id}-0001", DocumentId = doc.Id, KbKey = "controls", Ordinal = 1, PageStart = 2, PageEnd = 2, Content = "second", ContentHash = "h1", TokenEstimate = 2 }
        ];
        await repo.SaveIndexedAsync(doc, "# md", pages, chunks, _ct);

        Assert.Equal(DocumentStatus.Indexed, (await repo.GetDocumentAsync(doc.Id, _ct))!.Status);
        Assert.Equal(2, (await repo.GetChunksAsync(doc.Id, _ct)).Count);
        Assert.Equal(2, (await repo.GetChunkIdsAsync(doc.Id, _ct)).Count);
        var byId = await repo.GetChunksByIdAsync([chunks[1].ChunkId, "missing"], _ct);
        Assert.Equal("second", Assert.Single(byId).Value.Content);

        var content = await repo.GetContentAsync(doc.Id, "c1", _ct);
        Assert.Equal(2, content!.Value.Pages.Count);
        Assert.Null(await repo.GetContentAsync(doc.Id, "c2", _ct));

        Assert.Single(await repo.FindDocumentsAsync("controls", "TVUCXP683T", null, 50, _ct));
        Assert.Single(await repo.FindDocumentsAsync("controls", null, DocumentStatus.Indexed, 50, _ct));

        // Re-index with one chunk: the old chunk rows go.
        await repo.SaveIndexedAsync(doc, "# md", pages, [chunks[0]], _ct);
        Assert.Single(await repo.GetChunksAsync(doc.Id, _ct));

        var counts = (await repo.GetCountsAsync(_ct))["controls"];
        Assert.Equal(1, counts.Indexed);
        Assert.Equal(1, counts.Chunks);

        await repo.SetPendingAsync(doc.Id, _ct);
        await repo.SaveFailedAsync(doc.Id, "boom", "req-1", _ct);
        var failed = (await repo.GetDocumentAsync(doc.Id, _ct))!;
        Assert.Equal(DocumentStatus.Failed, failed.Status);
        Assert.Equal(1, failed.FailureCount);

        await repo.SaveSkippedAsync(doc.Id, "too big", _ct);
        await repo.MarkDeletedAsync(doc.Id, "removed from SharePoint", _ct);
        Assert.Equal(DocumentStatus.Deleted, (await repo.GetDocumentAsync(doc.Id, _ct))!.Status);
        Assert.Empty(await repo.GetChunksAsync(doc.Id, _ct));
    }

    [Fact]
    public async Task IngestRuns_AndEvents_RoundTrip_AndPurge()
    {
        await MigrateDocsAsync();
        var repo = Repository();
        var runId = await repo.StartRunAsync("controls", "manual", "admin@example.com", _ct);
        await repo.AddEventAsync(new IngestEvent { RunId = runId, KbKey = "controls", Level = "Error", EventType = "GraphError", Message = "403", HttpStatus = 403, RequestId = "r" }, _ct);
        await repo.CompleteRunAsync(new IngestRun { Id = runId, KbKey = "controls", Status = "Succeeded", FilesSeen = 3, Added = 1, PagesExtracted = 10, ExtractCostUsd = 0.1m }, _ct);

        var run = (await repo.GetRunAsync(runId, _ct))!;
        Assert.Equal("Succeeded", run.Status);
        Assert.Equal(10, run.PagesExtracted);
        Assert.Single(await repo.GetRunsAsync("controls", 10, _ct));
        Assert.Single(await repo.GetEventsAsync(runId, null, 10, _ct));

        Assert.Equal(0, await repo.PurgeEventsAsync(DateTime.UtcNow.AddDays(-1), _ct));
        Assert.Equal(1, await repo.PurgeEventsAsync(DateTime.UtcNow.AddMinutes(1), _ct));
    }

    [Fact]
    public async Task Traces_SaveReadFilterFeedbackTriageUsageAndPurge()
    {
        await MigrateDocsAsync();
        var traces = Traces();
        var trace = new QueryTrace
        {
            TurnId = Guid.NewGuid(), KbKey = "controls", UserEmail = "user@example.com", Client = "web", Question = "How many inputs?",
            ModelName = "claude-sonnet-5-5", StartedUtc = DateTime.UtcNow, CompletedUtc = DateTime.UtcNow, LatencyMs = 1200,
            Outcome = TurnOutcome.ValidatorReplaced, FinalAnswer = GroundingValidator.NotFoundMessage, SourcesJson = "[]",
            InputTokens = 1000, OutputTokens = 100, EmbeddingTokens = 12, CostUsd = 0.003m, ModelCallCount = 1, SearchCallCount = 1
        };
        trace.ModelCalls.Add(new ModelCallTrace { Iteration = 1, ModelName = "claude-sonnet-5-5", InputTokens = 1000, OutputTokens = 100, LatencyMs = 900, RequestId = "req" });
        trace.Retrievals.Add(new RetrievalTrace { Sequence = 1, QueryText = "inputs", KbKey = "controls", SearchMode = "HybridSemantic", ResultCount = 0 });
        trace.Validation = new ValidationTrace { RawAnswer = "8 inputs", Classification = "ValidatorReplaced", Replaced = true, ReplacedReason = "no citations" };
        await traces.SaveAsync(trace, _ct);

        var loaded = (await traces.GetAsync(trace.TurnId, _ct))!;
        Assert.Single(loaded.ModelCalls);
        Assert.Single(loaded.Retrievals);
        Assert.True(loaded.Validation!.Replaced);

        Assert.Single(await traces.ListAsync(new TurnFilter("controls", "user@example.com", TurnOutcome.ValidatorReplaced, false, true, DateTime.UtcNow.AddDays(-1), null), _ct));
        Assert.Single(await traces.FailureQueueAsync("controls", 10, _ct));

        Assert.False(await traces.SaveFeedbackAsync(trace.TurnId, "someone-else@example.com", -1, "no", _ct));
        Assert.True(await traces.SaveFeedbackAsync(trace.TurnId, "user@example.com", -1, "wrong", _ct));
        Assert.Single(await traces.ListAsync(new TurnFilter(null, null, null, true, false, null, null), _ct));

        await traces.SaveTriageAsync(trace.TurnId, TriageCause.NotRetrieved, "manual is p.4", "admin@example.com", _ct);
        Assert.Empty(await traces.FailureQueueAsync("controls", 10, _ct));
        Assert.Equal(TriageCause.NotRetrieved, (await traces.GetAsync(trace.TurnId, _ct))!.TriageCause);

        var usage = Assert.Single(await traces.UsageAsync(DateTime.UtcNow.Date, DateTime.UtcNow.Date.AddDays(1), "controls", _ct));
        Assert.Equal(1, usage.Questions);
        Assert.Equal(0.003m, usage.CostUsd);

        Assert.Equal(0, await traces.PurgeAsync(DateTime.UtcNow.AddDays(-1), _ct));
        Assert.True(await traces.PurgeAsync(DateTime.UtcNow.AddMinutes(1), _ct) >= 1);
        Assert.Null(await traces.GetAsync(trace.TurnId, _ct));
    }
}
