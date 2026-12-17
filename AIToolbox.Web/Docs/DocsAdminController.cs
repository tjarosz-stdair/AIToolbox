using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIToolbox.Web.Data;
using AIToolbox.Web.Ductwork;
using AIToolbox.Web.Models;
using AIToolbox.Web.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Data.SqlClient;

namespace AIToolbox.Web.Docs;

public sealed record DocsStatusRow(KnowledgeBase Kb, SyncState? Sync, KbDocumentCounts? Counts, ToolDefinition? Tool, IngestRun? LastRun);

public sealed record DocsStatusModel(DocsSetupReport Setup, IReadOnlyList<DocsStatusRow> Rows, IReadOnlyList<IngestRun> RecentRuns);

public sealed class KnowledgeBaseForm
{
    public bool IsNew { get; set; }

    [Required, RegularExpression("^[a-z][a-z0-9]{1,39}$", ErrorMessage = "Lower-case letters and digits, starting with a letter (it becomes part of passage ids).")]
    [Display(Name = "Key")]
    public string KbKey { get; set; } = string.Empty;

    [Required, StringLength(150)] [Display(Name = "Display name")]
    public string DisplayName { get; set; } = string.Empty;

    [StringLength(1000)]
    public string? Description { get; set; }

    [Required, StringLength(400)] [Display(Name = "SharePoint site URL")]
    public string SiteUrl { get; set; } = string.Empty;

    [Required, StringLength(200)] [Display(Name = "Document library")]
    public string LibraryName { get; set; } = "Documents";

    [StringLength(400)] [Display(Name = "Folder in the library (blank = whole library)")]
    public string? FolderPath { get; set; }

    [Required, StringLength(200)] [Display(Name = "File types")]
    public string FileExtensions { get; set; } = ".pdf";

    [StringLength(400)] [Display(Name = "Extra model-number pattern (regex, optional)")]
    public string? ModelNumberPattern { get; set; }

    [Range(15, 10080)] [Display(Name = "Sync every (minutes)")]
    public int SyncIntervalMinutes { get; set; } = 1440;

    [Display(Name = "Enabled (syncs and can be asked)")]
    public bool IsEnabled { get; set; }

    public string? ToolKey { get; set; }

    [Required(ErrorMessage = "Choose the SharePoint credential for this site's Microsoft 365 tenant.")]
    [Display(Name = "SharePoint credential")]
    public int? GraphResourceId { get; set; }

    /// <summary>The SharePoint (Graph) resources to choose from; filled by the controller, not posted.</summary>
    public IReadOnlyList<ExternalResource> GraphResources { get; set; } = [];
}

public sealed record DocumentListModel(IReadOnlyList<KnowledgeBase> Kbs, string? KbKey, string? Query, string? Status, IReadOnlyList<DocsDocument> Documents);

public sealed record DocumentDetailModel(DocsDocument Document, IReadOnlyList<StoredChunk> Chunks, IReadOnlyList<IngestEvent> Events);

public sealed record RunDetailModel(IngestRun Run, IReadOnlyList<IngestEvent> Events);

public sealed record SearchTesterModel(IReadOnlyList<KnowledgeBase> Kbs, string? KbKey, string? Query, string? ModelNumber,
    IReadOnlyDictionary<SearchMode, IReadOnlyList<SearchHit>>? Results, int EmbeddingTokens, string? Error);

public sealed record QuestionListModel(IReadOnlyList<KnowledgeBase> Kbs, TurnFilter Filter, int Days, IReadOnlyList<QueryTrace> Turns, string Heading);

public sealed record LoggedResult(int Rank, string? Label, bool PassedToModel, string ChunkId, long DocumentId, string FileName, int PageStart, int PageEnd,
    string? Heading, double Score, double? RerankerScore, int? KeywordRank, double? KeywordScore, int? VectorRank, double? VectorScore, string? ContentHash);

public sealed record RetrievalView(RetrievalTrace Trace, IReadOnlyList<LoggedResult> Results);

public sealed record QuestionDetailModel(
    QueryTrace Turn,
    IReadOnlyList<RetrievalView> Retrievals,
    IReadOnlyList<AnswerSource> Sources,
    IReadOnlySet<string> CitedChunkIds,
    IReadOnlyDictionary<string, StoredChunk> Chunks,
    QueryTrace? CompareTo);

public sealed record UsageModel(IReadOnlyList<KnowledgeBase> Kbs, string? KbKey, int Days, IReadOnlyList<UsageRow> Rows, IReadOnlyList<IngestRun> Runs);

/// <summary>
/// Document Q&amp;A administration and troubleshooting: knowledge bases and their sync, the document inspector, the search tester,
/// question traces (with replay and triage), the failure queue, and usage and cost. Per-user access is granted on Admin &gt; Tools,
/// one tool row per knowledge base.
/// </summary>
[Authorize(Policy = "AdminOnly")]
[Route("Admin/Docs")]
public sealed class DocsAdminController(
    DocsRepository repository,
    DocsTraceRepository traces,
    DocsStatusChecks statusChecks,
    DocsResources resources,
    DocsRetriever retriever,
    DocsChatService chat,
    IPlatformRepository platform,
    IConfiguration configuration,
    ILogger<DocsAdminController> logger) : Controller
{
    private const string Views = "~/Views/DocsAdmin/";

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var setup = await statusChecks.RunAsync(ct);
        if (!setup.SchemaReady) return View(Views + "Index.cshtml", new DocsStatusModel(setup, [], []));

        var kbs = await repository.GetKnowledgeBasesAsync(ct);
        var counts = await repository.GetCountsAsync(ct);
        var runs = await repository.GetRunsAsync(null, 15, ct);
        var rows = new List<DocsStatusRow>();
        foreach (var kb in kbs)
        {
            rows.Add(new DocsStatusRow(kb, await repository.GetSyncStateAsync(kb.KbKey, ct), counts.GetValueOrDefault(kb.KbKey),
                await platform.GetToolAsync(kb.ToolKey, ct), runs.FirstOrDefault(r => r.KbKey == kb.KbKey)));
        }

        return View(Views + "Index.cshtml", new DocsStatusModel(setup, rows, runs));
    }

    /// <summary>
    /// Creates or updates the docs schema on an administrator's request: the same embedded, idempotent migrations that
    /// Docs:RunMigrationsOnStartup would apply, without editing settings and restarting the site.
    /// </summary>
    [HttpPost("ApplySchema")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ApplySchema(CancellationToken ct)
    {
        try
        {
            var connectionString = configuration.GetConnectionString("AITools") ?? throw new InvalidOperationException("Missing ConnectionStrings:AITools.");
            var result = await DocsMigrationService.CreateRunner().MigrateAsync(connectionString, ct);
            logger.LogInformation("Docs schema applied from the admin page by {User}: applied {Applied}; already applied {Already}.",
                User.GetEmailAddress(), string.Join(", ", result.Applied), string.Join(", ", result.AlreadyApplied));
            TempData["StatusMessage"] = result.Applied.Count == 0
                ? "The database tables were already current."
                : $"Database tables updated (migration {string.Join(", ", result.Applied)} applied)."
                  + (result.Applied.Contains(1) ? " The 'Controls Manuals' knowledge base was added, disabled." : "");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Applying the docs schema from the admin page failed.");
            TempData["ErrorMessage"] = $"Applying the database tables failed: {ex.Message}" +
                (ex is SqlException { Number: 262 or 2760 or 1088 or 15247 } ? " The site's SQL login needs permission to create schemas and tables (for example db_ddladmin) for this one step." : "");
        }

        return RedirectToAction(nameof(Index));
    }

    /// <summary>Any page that reaches a docs table before the schema exists goes back to the status page, which says what to do.</summary>
    public override void OnActionExecuted(ActionExecutedContext context)
    {
        if (context.Exception is SqlException { Number: 208 } && context.ActionDescriptor.RouteValues["action"] != nameof(Index))
        {
            TempData["ErrorMessage"] = "The Document Q&A database tables don't exist yet. Apply them from the checklist below first.";
            context.Result = RedirectToAction(nameof(Index));
            context.ExceptionHandled = true;
        }

        base.OnActionExecuted(context);
    }

    // ---- Knowledge bases ----

    [HttpGet("KnowledgeBase")]
    public async Task<IActionResult> EditKnowledgeBase(string? kb, CancellationToken ct)
    {
        var graphResources = await resources.GetGraphResourcesAsync(ct);
        if (string.IsNullOrWhiteSpace(kb))
        {
            // With a single SharePoint credential there's nothing to choose; with several, the admin must pick the site's tenant.
            var enabled = graphResources.Where(r => r.IsEnabled).ToList();
            return View(Views + "KnowledgeBase.cshtml", new KnowledgeBaseForm
            {
                IsNew = true,
                GraphResourceId = enabled.Count == 1 ? enabled[0].Id : null,
                GraphResources = graphResources
            });
        }

        var existing = await repository.GetKnowledgeBaseAsync(kb, ct);
        if (existing is null) return NotFound();
        return View(Views + "KnowledgeBase.cshtml", new KnowledgeBaseForm
        {
            GraphResourceId = existing.GraphResourceId,
            GraphResources = graphResources,
            KbKey = existing.KbKey,
            DisplayName = existing.DisplayName,
            Description = existing.Description,
            SiteUrl = existing.SiteUrl,
            LibraryName = existing.LibraryName,
            FolderPath = existing.FolderPath,
            FileExtensions = existing.FileExtensions,
            ModelNumberPattern = existing.ModelNumberPattern,
            SyncIntervalMinutes = existing.SyncIntervalMinutes,
            IsEnabled = existing.IsEnabled,
            ToolKey = existing.ToolKey
        });
    }

    /// <summary>
    /// Saves a knowledge base. A new one also gets its own tool row (DocsChat:{Name}), disabled and approval-only, so nobody can
    /// ask it until an admin enables that tool and grants people on Admin &gt; Tools.
    /// </summary>
    [HttpPost("KnowledgeBase")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> EditKnowledgeBase(KnowledgeBaseForm form, CancellationToken ct)
    {
        if (!Uri.TryCreate(form.SiteUrl, UriKind.Absolute, out var site) || site.Scheme != Uri.UriSchemeHttps || !site.Host.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase))
            ModelState.AddModelError(nameof(form.SiteUrl), "Enter the site's https://….sharepoint.com/sites/… address.");
        if (!string.IsNullOrWhiteSpace(form.ModelNumberPattern))
        {
            try { _ = new Regex(form.ModelNumberPattern, RegexOptions.None, TimeSpan.FromSeconds(1)); }
            catch (ArgumentException ex) { ModelState.AddModelError(nameof(form.ModelNumberPattern), ex.Message); }
        }

        form.GraphResources = await resources.GetGraphResourcesAsync(ct);
        if (form.GraphResourceId is int graphId && form.GraphResources.All(r => r.Id != graphId))
            ModelState.AddModelError(nameof(form.GraphResourceId), "That SharePoint credential no longer exists; choose another.");

        var existing = form.IsNew ? null : await repository.GetKnowledgeBaseAsync(form.KbKey, ct);
        if (form.IsNew && await repository.GetKnowledgeBaseAsync(form.KbKey, ct) is not null)
            ModelState.AddModelError(nameof(form.KbKey), "A knowledge base with this key already exists.");
        if (!form.IsNew && existing is null) return NotFound();
        if (!ModelState.IsValid) return View(Views + "KnowledgeBase.cshtml", form);

        var toolKey = existing?.ToolKey ?? DocsTool.KbToolKeyPrefix + char.ToUpperInvariant(form.KbKey[0]) + form.KbKey[1..];
        if (await platform.GetToolAsync(toolKey, ct) is null)
        {
            await platform.SaveToolAsync(new ToolDefinition
            {
                ToolKey = toolKey,
                DisplayName = $"Document Q&A: {form.DisplayName}",
                Description = $"Answers questions from the '{form.DisplayName}' SharePoint library, citing the documents it used. Grant users access here.",
                IsEnabled = false,
                AccessMode = ToolAccessMode.RequiresApproval
            }, null, ct);
        }

        await repository.SaveKnowledgeBaseAsync(new KnowledgeBase
        {
            KbKey = form.KbKey,
            DisplayName = form.DisplayName.Trim(),
            Description = form.Description?.Trim(),
            ToolKey = toolKey,
            SiteUrl = form.SiteUrl.Trim().TrimEnd('/'),
            LibraryName = form.LibraryName.Trim(),
            FolderPath = (form.FolderPath ?? string.Empty).Trim().Trim('/'),
            FileExtensions = form.FileExtensions.Trim(),
            ModelNumberPattern = string.IsNullOrWhiteSpace(form.ModelNumberPattern) ? null : form.ModelNumberPattern.Trim(),
            SyncIntervalMinutes = form.SyncIntervalMinutes,
            IsEnabled = form.IsEnabled,
            GraphResourceId = form.GraphResourceId
        }, ct);

        TempData["StatusMessage"] = form.IsNew
            ? $"Knowledge base saved. Its access tool '{toolKey}' was created disabled: enable it, choose an AI provider and grant users on Admin > Tools."
            : "Knowledge base saved.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("Sync/{kbKey}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Sync(string kbKey, bool full, CancellationToken ct)
    {
        await repository.RequestSyncAsync(kbKey, full, ct);
        TempData["StatusMessage"] = full
            ? "Full re-sync requested. It starts within a minute; documents whose content is unchanged reuse their stored extraction."
            : "Sync requested. It starts within a minute.";
        return RedirectToAction(nameof(Index));
    }

    [HttpGet("Runs/{id:long}")]
    public async Task<IActionResult> Run(long id, CancellationToken ct)
    {
        var run = await repository.GetRunAsync(id, ct);
        if (run is null) return NotFound();
        return View(Views + "Run.cshtml", new RunDetailModel(run, await repository.GetEventsAsync(id, null, 2000, ct)));
    }

    // ---- Document inspector ----

    [HttpGet("Documents")]
    public async Task<IActionResult> Documents(string? kb, string? q, string? status, CancellationToken ct)
    {
        var kbs = await repository.GetKnowledgeBasesAsync(ct);
        var kbKey = kb ?? kbs.FirstOrDefault()?.KbKey;
        var documents = kbKey is null ? [] : await repository.FindDocumentsAsync(kbKey, q, status, 300, ct);
        return View(Views + "Documents.cshtml", new DocumentListModel(kbs, kbKey, q, status, documents));
    }

    [HttpGet("Documents/{id:long}")]
    public async Task<IActionResult> Document(long id, CancellationToken ct)
    {
        var document = await repository.GetDocumentAsync(id, ct);
        if (document is null) return NotFound();
        return View(Views + "Document.cshtml", new DocumentDetailModel(document, await repository.GetChunksAsync(id, ct), await repository.GetEventsAsync(null, id, 200, ct)));
    }

    [HttpPost("Documents/{id:long}/Reindex")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Reindex(long id, CancellationToken ct)
    {
        var document = await repository.GetDocumentAsync(id, ct);
        if (document is null) return NotFound();
        await repository.SetPendingAsync(id, ct);
        await repository.RequestSyncAsync(document.KbKey, full: false, ct);
        TempData["StatusMessage"] = "Re-index queued; it runs with the next sync, within a minute. The stored extraction is reused if the file is unchanged.";
        return RedirectToAction(nameof(Document), new { id });
    }

    // ---- Search tester ----

    [HttpGet("Search")]
    public async Task<IActionResult> Search(string? kb, string? q, string? modelNumber, CancellationToken ct)
    {
        var kbs = await repository.GetKnowledgeBasesAsync(ct);
        var kbKey = kb ?? kbs.FirstOrDefault()?.KbKey;
        if (string.IsNullOrWhiteSpace(q) || kbKey is null)
            return View(Views + "Search.cshtml", new SearchTesterModel(kbs, kbKey, q, modelNumber, null, 0, null));

        var knowledgeBase = kbs.First(k => k.KbKey == kbKey);
        try
        {
            var (results, tokens) = await retriever.CompareAsync(knowledgeBase, q, modelNumber, 20, ct);
            return View(Views + "Search.cshtml", new SearchTesterModel(kbs, kbKey, q, modelNumber, results, tokens, null));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return View(Views + "Search.cshtml", new SearchTesterModel(kbs, kbKey, q, modelNumber, null, 0, ex.Message));
        }
    }

    // ---- Questions (traces) ----

    [HttpGet("Questions")]
    public async Task<IActionResult> Questions(string? kb, string? user, string? outcome, bool negative = false, bool untriaged = false, int days = 14, CancellationToken ct = default)
    {
        days = Math.Clamp(days, 1, 365);
        var filter = new TurnFilter(kb, user, outcome, negative, untriaged, DateTime.UtcNow.AddDays(-days), null, 300);
        return View(Views + "Questions.cshtml", new QuestionListModel(await repository.GetKnowledgeBasesAsync(ct), filter, days, await traces.ListAsync(filter, ct), "Questions"));
    }

    [HttpGet("Failures")]
    public async Task<IActionResult> Failures(string? kb, CancellationToken ct)
    {
        var filter = new TurnFilter(kb, null, null, false, true, null, null, 300);
        return View(Views + "Questions.cshtml", new QuestionListModel(await repository.GetKnowledgeBasesAsync(ct), filter, 0,
            await traces.FailureQueueAsync(kb, 300, ct), "Failure queue"));
    }

    [HttpGet("Questions/Open")]
    public IActionResult OpenTurn(string? turnId)
    {
        if (Guid.TryParse(turnId?.Trim(), out var id)) return RedirectToAction(nameof(Question), new { turnId = id });
        TempData["StatusMessage"] = "That isn't a valid reference id.";
        return RedirectToAction(nameof(Questions));
    }

    [HttpGet("Questions/{turnId:guid}")]
    public async Task<IActionResult> Question(Guid turnId, Guid? compare, CancellationToken ct)
    {
        var turn = await traces.GetAsync(turnId, ct);
        if (turn is null) return NotFound();

        var retrievals = turn.Retrievals.Select(r => new RetrievalView(r, ParseResults(r.ResultsJson))).ToList();
        var sources = string.IsNullOrWhiteSpace(turn.SourcesJson) ? [] : JsonSerializer.Deserialize<List<AnswerSource>>(turn.SourcesJson) ?? [];
        var cited = sources.SelectMany(s => s.ChunkIds).ToHashSet(StringComparer.Ordinal);
        var passed = retrievals.SelectMany(r => r.Results).Where(r => r.PassedToModel).Select(r => r.ChunkId).Distinct().ToList();
        var chunks = await repository.GetChunksByIdAsync(passed, ct);
        var compareTo = compare is { } other ? await traces.GetAsync(other, ct) : turn.ReplayOfTurnId is { } original ? await traces.GetAsync(original, ct) : null;

        return View(Views + "Question.cshtml", new QuestionDetailModel(turn, retrievals, sources, cited, chunks, compareTo));
    }

    [HttpPost("Questions/{turnId:guid}/Triage")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Triage(Guid turnId, string? cause, string? notes, CancellationToken ct)
    {
        if (cause is not null && TriageCause.All.All(c => c.Value != cause)) return BadRequest();
        await traces.SaveTriageAsync(turnId, string.IsNullOrWhiteSpace(cause) ? null : cause, notes, User.GetEmailAddress() ?? "admin", ct);
        TempData["StatusMessage"] = "Triage saved.";
        return RedirectToAction(nameof(Question), new { turnId });
    }

    /// <summary>
    /// Asks the same question again against today's index, prompt and model, as a single question with no conversation, and shows
    /// the two runs side by side. Note: an original that relied on earlier conversation turns ("this controller") can't be replayed exactly.
    /// </summary>
    [HttpPost("Questions/{turnId:guid}/Replay")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Replay(Guid turnId, CancellationToken ct)
    {
        var original = await traces.GetAsync(turnId, ct);
        if (original is null) return NotFound();
        var kb = await repository.GetKnowledgeBaseAsync(original.KbKey, ct);
        if (kb is null) return NotFound();

        var result = await chat.AskAsync(
            new DocsTurnRequest(kb, User.GetEmailAddress() ?? "admin", original.Question, "replay", null, UseConversation: false, ReplayOfTurnId: turnId),
            null, ct);
        await chat.SaveTraceAsync(result.Trace);
        return RedirectToAction(nameof(Question), new { turnId = result.TurnId, compare = turnId });
    }

    // ---- Usage and cost ----

    [HttpGet("Usage")]
    public async Task<IActionResult> Usage(string? kb, int days = 30, CancellationToken ct = default)
    {
        days = Math.Clamp(days, 1, 366);
        var rows = await traces.UsageAsync(DateTime.UtcNow.Date.AddDays(-days + 1), DateTime.UtcNow.Date.AddDays(1), kb, ct);
        var runs = (await repository.GetRunsAsync(kb, 500, ct)).Where(r => r.StartedUtc >= DateTime.UtcNow.Date.AddDays(-days + 1)).ToList();
        return View(Views + "Usage.cshtml", new UsageModel(await repository.GetKnowledgeBasesAsync(ct), kb, days, rows, runs));
    }

    [HttpGet("Usage.csv")]
    public async Task<IActionResult> UsageCsv(string? kb, int days = 30, CancellationToken ct = default)
    {
        days = Math.Clamp(days, 1, 366);
        var rows = await traces.UsageAsync(DateTime.UtcNow.Date.AddDays(-days + 1), DateTime.UtcNow.Date.AddDays(1), kb, ct);
        var csv = new StringBuilder("Day,KnowledgeBase,User,Model,Questions,InputTokens,OutputTokens,EmbeddingTokens,EstimatedCostUsd,NotFound,Errors\n");
        foreach (var r in rows)
        {
            csv.AppendLine(string.Join(',', r.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Csv(r.KbKey), Csv(r.UserEmail), Csv(r.ModelName),
                r.Questions, r.InputTokens, r.OutputTokens, r.EmbeddingTokens, r.CostUsd.ToString("0.000000", CultureInfo.InvariantCulture), r.NotFound, r.Errors));
        }

        return File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv", $"docs-usage-{DateTime.UtcNow:yyyyMMdd}.csv");
    }

    private static string Csv(string? value)
    {
        var v = value ?? string.Empty;
        // A leading =, +, - or @ would be run as a formula by Excel.
        if (v.Length > 0 && "=+-@".Contains(v[0])) v = "'" + v;
        return v.Contains(',') || v.Contains('"') || v.Contains('\n') ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    private static IReadOnlyList<LoggedResult> ParseResults(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<LoggedResult>>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
