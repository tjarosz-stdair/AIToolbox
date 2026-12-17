using System.Security.Claims;
using AIToolbox.Ductwork.Core.Data;
using AIToolbox.Web.Data;
using AIToolbox.Web.Models;
using AIToolbox.Web.Security;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace AIToolbox.Web.Docs;

public static class DocsTool
{
    /// <summary>The key Document Q&amp;A logs under (its own log file) and its surface name in conversation records.</summary>
    public const string ToolKey = "DocsChat";

    /// <summary>Each knowledge base's access is a ToolDefinitions row named DocsChat:{something}.</summary>
    public const string KbToolKeyPrefix = "DocsChat:";

    public const string Surface = "docs";
    public const string Schema = "docs";
}

public sealed class DocsOptions
{
    /// <summary>Applies the docs schema migrations at startup. Off unless turned on, like Ductwork's, so a deploy never changes the database by accident.</summary>
    public bool RunMigrationsOnStartup { get; set; }

    /// <summary>Runs the background sync. Turn off to stop all SharePoint reading and indexing without disabling the knowledge bases.</summary>
    public bool SyncEnabled { get; set; } = true;

    public int MaxConcurrentDocuments { get; set; } = 4;
    public long MaxFileBytes { get; set; } = 200L * 1024 * 1024;

    /// <summary>A document that fails this many times in a row is left Failed until its content changes or an admin re-indexes it.</summary>
    public int MaxDocumentAttempts { get; set; } = 3;

    /// <summary>A sync that has not reported progress for this long is treated as crashed, and another may start.</summary>
    public int SyncStaleAfterMinutes { get; set; } = 30;

    /// <summary>Question traces and ingest events are kept this long, so a problem reported weeks later can still be investigated.</summary>
    public int TraceRetentionDays { get; set; } = 180;

    /// <summary>Passages given to the model per search. The trace records more (<see cref="SearchResultsLogged"/>) to show what nearly made it.</summary>
    public int PassagesPerSearch { get; set; } = 8;
    public int SearchResultsLogged { get; set; } = 20;
    public int MaxSearchesPerTurn { get; set; } = 4;

    /// <summary>Also runs keyword-only and vector-only searches for every chatbot search, so the trace shows each passage's three scores. Costs no money; adds a little latency.</summary>
    public bool TraceSubScores { get; set; } = true;

    public int TurnCap { get; set; } = 20;
    public int InactivityMinutes { get; set; } = 60;

    // Published prices, used only for the cost figures in the logs and reports. Update them if Azure's prices change.
    public decimal DocumentIntelligenceUsdPerThousandPages { get; set; } = 10m;
    public decimal EmbeddingUsdPerMillionTokens { get; set; } = 0.13m;
}

public static class DocsServiceCollectionExtensions
{
    public static IServiceCollection AddDocs(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<DocsOptions>(configuration.GetSection("Docs"));

        services.AddHttpClient(GraphDriveClient.HttpClientName, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("AIToolbox/1.0");
            client.Timeout = TimeSpan.FromMinutes(5);
        });
        services.AddHttpClient(EmbeddingClient.HttpClientName, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("AIToolbox/1.0");
            client.Timeout = TimeSpan.FromSeconds(60);
        });

        services.AddSingleton<DocsDb>();
        services.AddSingleton<DocsRepository>();
        services.AddSingleton<DocsTraceRepository>();
        services.AddSingleton<GraphDriveClient>();
        services.AddSingleton<LayoutExtractor>();
        services.AddSingleton<EmbeddingClient>();
        services.AddSingleton<DocsSearchIndex>();
        services.AddScoped<DocsResources>();
        services.AddScoped<DocsStatusChecks>();
        services.AddScoped<DocsIngestService>();
        services.AddScoped<DocsAccess>();
        services.AddScoped<DocsRetriever>();
        services.AddScoped<DocsChatService>();

        services.AddHostedService<DocsMigrationService>();
        services.AddHostedService<DocsSyncService>();
        return services;
    }
}

/// <summary>Applies the docs schema when Docs:RunMigrationsOnStartup is on.</summary>
public sealed class DocsMigrationService(IOptions<DocsOptions> options, IConfiguration configuration, ILogger<DocsMigrationService> logger) : IHostedService
{
    public static MigrationRunner CreateRunner() =>
        new(MigrationRunner.LoadEmbedded(typeof(DocsMigrationService).Assembly, "AIToolbox.Web.Docs.Migrations."), DocsTool.Schema);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.RunMigrationsOnStartup)
        {
            logger.LogInformation("Docs migrations are not run at startup (Docs:RunMigrationsOnStartup is off).");
            return;
        }

        var connectionString = configuration.GetConnectionString("AITools")
            ?? throw new InvalidOperationException("Missing ConnectionStrings:AITools.");
        var result = await CreateRunner().MigrateAsync(connectionString, cancellationToken);
        logger.LogInformation("Docs migrations applied: {Applied}; already applied: {Already}.",
            string.Join(", ", result.Applied), string.Join(", ", result.AlreadyApplied));
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Every minute: syncs each enabled knowledge base that is due (its interval has passed, or an admin pressed Sync now), one at
/// a time, and once a day purges traces and ingest events older than the retention period. A database without the docs schema
/// is not an error: the feature is simply off until the schema is applied.
/// </summary>
public sealed class DocsSyncService(IServiceScopeFactory scopes, IOptions<DocsOptions> options, ILogger<DocsSyncService> logger) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);
    private DateTime _lastPurgeUtc = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (options.Value.SyncEnabled) await SyncDueAsync(stoppingToken);
                await PurgeIfDueAsync(stoppingToken);
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                logger.LogDebug("The docs schema is not applied yet; Document Q&A sync has nothing to do.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "The Document Q&A sync loop failed; it will try again in a minute.");
            }

            try { await Task.Delay(Tick, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task SyncDueAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<DocsRepository>();

        foreach (var kb in await repository.GetKnowledgeBasesAsync(ct))
        {
            if (!kb.IsEnabled) continue;
            var state = await repository.GetSyncStateAsync(kb.KbKey, ct);
            if (state is null) continue;

            var requested = state.SyncRequestedUtc is not null;
            var due = state.LastSyncStartedUtc is null
                || DateTime.UtcNow - state.LastSyncStartedUtc.Value >= TimeSpan.FromMinutes(Math.Max(15, kb.SyncIntervalMinutes));
            if (!requested && !due) continue;

            var trigger = state.FullResyncRequested ? SyncTrigger.FullResync : requested ? SyncTrigger.Manual : SyncTrigger.Scheduled;
            await using var runScope = scopes.CreateAsyncScope();
            var ingest = runScope.ServiceProvider.GetRequiredService<DocsIngestService>();
            await ingest.SyncAsync(kb, trigger, requested ? "admin" : null, ct);
        }
    }

    private async Task PurgeIfDueAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow - _lastPurgeUtc < TimeSpan.FromDays(1)) return;
        _lastPurgeUtc = DateTime.UtcNow;

        await using var scope = scopes.CreateAsyncScope();
        var cutoff = DateTime.UtcNow.AddDays(-Math.Max(7, options.Value.TraceRetentionDays));
        var traces = scope.ServiceProvider.GetRequiredService<DocsTraceRepository>();
        var repository = scope.ServiceProvider.GetRequiredService<DocsRepository>();

        int removed, total = 0;
        do { removed = await traces.PurgeAsync(cutoff, ct); total += removed; } while (removed > 0);
        int events, eventTotal = 0;
        do { events = await repository.PurgeEventsAsync(cutoff, ct); eventTotal += events; } while (events > 0);

        if (total + eventTotal > 0)
            logger.LogInformation("Purged {Turns} question trace(s) and {Events} ingest event(s) older than {Cutoff:yyyy-MM-dd}.", total, eventTotal, cutoff);
    }
}

/// <summary>
/// Which knowledge bases a signed-in person may ask. Each knowledge base has its own ToolDefinitions row, so access is granted
/// per knowledge base on the existing Admin &gt; Tools page. Every chat request checks this on the server; the knowledge base
/// a search is filtered to always comes from here, never from the client or the model.
/// </summary>
public sealed class DocsAccess(DocsRepository repository, IPlatformRepository platform, IAccessControlService accessControl)
{
    public async Task<(string? Email, IReadOnlyList<KnowledgeBase> KnowledgeBases)> GetAllowedAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        if (user.IsApiConsumer()) return (null, []);

        var access = await accessControl.GetAccessAsync(user, ct);
        if (!access.IsAllowed || string.IsNullOrWhiteSpace(access.Email)) return (null, []);

        List<KnowledgeBase> knowledgeBases;
        try
        {
            knowledgeBases = await repository.GetKnowledgeBasesAsync(ct);
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            // The docs schema hasn't been applied yet: the feature isn't set up, so nobody has a knowledge base to ask.
            return (access.Email, []);
        }

        var allowed = new List<KnowledgeBase>();
        foreach (var kb in knowledgeBases)
        {
            if (!kb.IsEnabled) continue;
            var tool = await platform.GetToolAsync(kb.ToolKey, ct);
            if (tool is null || !tool.IsEnabled) continue;
            if (tool.AccessMode == ToolAccessMode.OpenToAllAuthenticated
                || await platform.IsUserAllowedForToolAsync(tool.ToolKey, access.Email, ct))
            {
                allowed.Add(kb);
            }
        }

        return (access.Email, allowed);
    }

    /// <summary>The knowledge base if the person may ask it; null otherwise (unknown, disabled, or not granted look the same).</summary>
    public async Task<(string? Email, KnowledgeBase? KnowledgeBase)> GetIfAllowedAsync(ClaimsPrincipal user, string kbKey, CancellationToken ct)
    {
        var (email, allowed) = await GetAllowedAsync(user, ct);
        return (email, allowed.FirstOrDefault(k => string.Equals(k.KbKey, kbKey, StringComparison.OrdinalIgnoreCase)));
    }
}
