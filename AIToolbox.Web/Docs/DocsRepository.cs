using System.Text.Json;
using Microsoft.Data.SqlClient;
using static AIToolbox.Web.Docs.DocsDb;

namespace AIToolbox.Web.Docs;

/// <summary>Knowledge bases, their sync state, the documents synced into them, their passages, and ingest logging.</summary>
public sealed class DocsRepository(DocsDb db)
{
    private const int UniqueViolation = 2627;
    private const int DuplicateKey = 2601;

    // ---- Knowledge bases ----

    public Task<List<KnowledgeBase>> GetKnowledgeBasesAsync(CancellationToken ct) =>
        db.QueryAsync("SELECT * FROM docs.KnowledgeBases ORDER BY DisplayName;", MapKb, ct);

    public Task<KnowledgeBase?> GetKnowledgeBaseAsync(string kbKey, CancellationToken ct) =>
        db.QuerySingleAsync("SELECT * FROM docs.KnowledgeBases WHERE KbKey = @k;", MapKb, ct, P("@k", kbKey));

    /// <summary>
    /// Creates or updates a knowledge base. A change to where its documents live clears the resolved ids and the delta link,
    /// so the next sync starts over from the new location (documents from the old location are then marked deleted).
    /// </summary>
    public async Task SaveKnowledgeBaseAsync(KnowledgeBase kb, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);

        var updated = await ExecuteAsync(connection, tx, """
            UPDATE docs.KnowledgeBases
               SET DisplayName = @name, Description = @desc, ToolKey = @tool, FileExtensions = @ext,
                   ModelNumberPattern = @pattern, SyncIntervalMinutes = @interval, IsEnabled = @enabled, GraphResourceId = @graph,
                   SiteId = CASE WHEN SiteUrl = @site AND LibraryName = @lib AND FolderPath = @folder THEN SiteId END,
                   DriveId = CASE WHEN SiteUrl = @site AND LibraryName = @lib AND FolderPath = @folder THEN DriveId END,
                   FolderItemId = CASE WHEN SiteUrl = @site AND LibraryName = @lib AND FolderPath = @folder THEN FolderItemId END,
                   SiteUrl = @site, LibraryName = @lib, FolderPath = @folder, UpdatedUtc = SYSUTCDATETIME()
             OUTPUT deleted.SiteUrl, deleted.LibraryName, deleted.FolderPath
             WHERE KbKey = @k;
            """, ct, KbParams(kb));

        if (updated == 0)
        {
            await ExecuteAsync(connection, tx, """
                INSERT INTO docs.KnowledgeBases (KbKey, DisplayName, Description, ToolKey, SiteUrl, LibraryName, FolderPath, FileExtensions, ModelNumberPattern, SyncIntervalMinutes, IsEnabled, GraphResourceId)
                VALUES (@k, @name, @desc, @tool, @site, @lib, @folder, @ext, @pattern, @interval, @enabled, @graph);
                INSERT INTO docs.SyncState (KbKey) VALUES (@k);
                """, ct, KbParams(kb));
        }
        else
        {
            // The location changed if the resolved ids were just cleared; the delta link and folder map belong to the old location.
            await ExecuteAsync(connection, tx, """
                UPDATE s SET DeltaLink = NULL, FoldersJson = NULL, FullResyncRequested = 1
                  FROM docs.SyncState s JOIN docs.KnowledgeBases k ON k.KbKey = s.KbKey
                 WHERE s.KbKey = @k AND k.DriveId IS NULL AND s.DeltaLink IS NOT NULL;
                """, ct, P("@k", kb.KbKey));
        }

        await tx.CommitAsync(ct);
    }

    private static SqlParameter[] KbParams(KnowledgeBase kb) =>
    [
        P("@k", kb.KbKey), P("@name", kb.DisplayName), P("@desc", kb.Description), P("@tool", kb.ToolKey),
        P("@site", kb.SiteUrl), P("@lib", kb.LibraryName), P("@folder", kb.FolderPath ?? string.Empty),
        P("@ext", kb.FileExtensions), P("@pattern", kb.ModelNumberPattern), P("@interval", kb.SyncIntervalMinutes), P("@enabled", kb.IsEnabled), P("@graph", kb.GraphResourceId)
    ];

    public Task SaveResolvedLocationAsync(string kbKey, DriveLocation location, CancellationToken ct) =>
        db.ExecuteAsync("UPDATE docs.KnowledgeBases SET SiteId = @s, DriveId = @d, FolderItemId = @f WHERE KbKey = @k;", ct,
            P("@k", kbKey), P("@s", location.SiteId), P("@d", location.DriveId), P("@f", location.FolderItemId));

    private static KnowledgeBase MapKb(SqlDataReader r) => new()
    {
        KbKey = r.Str("KbKey"),
        DisplayName = r.Str("DisplayName"),
        Description = r.StrN("Description"),
        ToolKey = r.Str("ToolKey"),
        SiteUrl = r.Str("SiteUrl"),
        LibraryName = r.Str("LibraryName"),
        FolderPath = r.Str("FolderPath"),
        FileExtensions = r.Str("FileExtensions"),
        ModelNumberPattern = r.StrN("ModelNumberPattern"),
        SyncIntervalMinutes = r.Int("SyncIntervalMinutes"),
        IsEnabled = r.Bool("IsEnabled"),
        GraphResourceId = r.IntN("GraphResourceId"),
        SiteId = r.StrN("SiteId"),
        DriveId = r.StrN("DriveId"),
        FolderItemId = r.StrN("FolderItemId"),
        CreatedUtc = r.Date("CreatedUtc"),
        UpdatedUtc = r.Date("UpdatedUtc")
    };

    // ---- Sync state ----

    public Task<SyncState?> GetSyncStateAsync(string kbKey, CancellationToken ct) =>
        db.QuerySingleAsync("SELECT * FROM docs.SyncState WHERE KbKey = @k;", r => new SyncState
        {
            KbKey = r.Str("KbKey"),
            DeltaLink = r.StrN("DeltaLink"),
            LastSyncStartedUtc = r.DateN("LastSyncStartedUtc"),
            LastSyncCompletedUtc = r.DateN("LastSyncCompletedUtc"),
            LastSyncStatus = r.StrN("LastSyncStatus"),
            SyncRequestedUtc = r.DateN("SyncRequestedUtc"),
            FullResyncRequested = r.Bool("FullResyncRequested"),
            FoldersJson = r.StrN("FoldersJson")
        }, ct, P("@k", kbKey));

    public Task RequestSyncAsync(string kbKey, bool full, CancellationToken ct) =>
        db.ExecuteAsync("UPDATE docs.SyncState SET SyncRequestedUtc = SYSUTCDATETIME(), FullResyncRequested = CASE WHEN @full = 1 THEN 1 ELSE FullResyncRequested END WHERE KbKey = @k;",
            ct, P("@k", kbKey), P("@full", full));

    /// <summary>
    /// Claims the knowledge base for one sync. Fails if another sync started in the last <paramref name="staleAfter"/> and has not
    /// finished, so two app instances (or a restart mid-sync) never sync the same library at once.
    /// </summary>
    public async Task<bool> TryClaimSyncAsync(string kbKey, TimeSpan staleAfter, CancellationToken ct) =>
        await db.ExecuteAsync("""
            UPDATE docs.SyncState
               SET LastSyncStartedUtc = SYSUTCDATETIME(), LastSyncStatus = 'Running', SyncRequestedUtc = NULL
             WHERE KbKey = @k
               AND (LastSyncStatus IS NULL OR LastSyncStatus <> 'Running' OR LastSyncStartedUtc < DATEADD(SECOND, -@stale, SYSUTCDATETIME()));
            """, ct, P("@k", kbKey), P("@stale", (int)staleAfter.TotalSeconds)) == 1;

    public Task SaveDeltaAsync(string kbKey, string? deltaLink, string? foldersJson, CancellationToken ct) =>
        db.ExecuteAsync("UPDATE docs.SyncState SET DeltaLink = @d, FoldersJson = @f, FullResyncRequested = 0 WHERE KbKey = @k;",
            ct, P("@k", kbKey), Text("@d", deltaLink), Text("@f", foldersJson));

    public Task CompleteSyncAsync(string kbKey, string status, CancellationToken ct) =>
        db.ExecuteAsync("UPDATE docs.SyncState SET LastSyncCompletedUtc = SYSUTCDATETIME(), LastSyncStatus = @s WHERE KbKey = @k;",
            ct, P("@k", kbKey), P("@s", status));

    /// <summary>Keeps a long sync's claim fresh, so it is not mistaken for a crashed one.</summary>
    public Task HeartbeatSyncAsync(string kbKey, CancellationToken ct) =>
        db.ExecuteAsync("UPDATE docs.SyncState SET LastSyncStartedUtc = SYSUTCDATETIME() WHERE KbKey = @k AND LastSyncStatus = 'Running';", ct, P("@k", kbKey));

    // ---- Documents ----

    public Task<List<DocsDocument>> GetDocumentsAsync(string kbKey, CancellationToken ct) =>
        db.QueryAsync("SELECT * FROM docs.Documents WHERE KbKey = @k;", MapDocument, ct, P("@k", kbKey));

    public Task<DocsDocument?> GetDocumentAsync(long id, CancellationToken ct) =>
        db.QuerySingleAsync("SELECT * FROM docs.Documents WHERE Id = @id;", MapDocument, ct, P("@id", id));

    /// <summary>Documents for the inspector, matched by file name, folder, or a model number found in them.</summary>
    public Task<List<DocsDocument>> FindDocumentsAsync(string kbKey, string? text, string? status, int top, CancellationToken ct) =>
        db.QueryAsync($"""
            SELECT TOP (@top) * FROM docs.Documents
             WHERE KbKey = @k
               AND (@status IS NULL OR Status = @status)
               AND (@t IS NULL OR FileName LIKE @like OR FolderPath LIKE @like OR ModelNumbers LIKE @like)
             ORDER BY CASE Status WHEN 'Failed' THEN 0 WHEN 'Pending' THEN 1 ELSE 2 END, FileName;
            """, MapDocument, ct,
            P("@k", kbKey), P("@top", top), P("@status", string.IsNullOrWhiteSpace(status) ? null : status),
            P("@t", string.IsNullOrWhiteSpace(text) ? null : text),
            P("@like", string.IsNullOrWhiteSpace(text) ? null : "%" + EscapeLike(text.Trim()) + "%"));

    private static string EscapeLike(string value) => value.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");

    /// <summary>Inserts a newly seen document or updates a known one's location and content tag, and sets its status.</summary>
    public async Task<long> UpsertDocumentAsync(DocsDocument d, CancellationToken ct)
    {
        var parameters = new Func<SqlParameter[]>(() =>
        [
            P("@k", d.KbKey), P("@item", d.DriveItemId), P("@parent", d.ParentItemId), P("@name", d.FileName),
            P("@folder", d.FolderPath), P("@url", d.WebUrl), P("@tag", d.ETag), P("@size", d.SizeBytes),
            P("@modified", d.SourceModifiedUtc), P("@status", d.Status), P("@reason", d.StatusReason)
        ]);

        const string update = """
            UPDATE docs.Documents
               SET ParentItemId = @parent, FileName = @name, FolderPath = @folder, WebUrl = @url, SizeBytes = @size,
                   SourceModifiedUtc = @modified, Status = @status, StatusReason = @reason,
                   FailureCount = CASE WHEN ISNULL(ETag, N'') <> ISNULL(@tag, N'') THEN 0 ELSE FailureCount END,
                   ETag = @tag, UpdatedUtc = SYSUTCDATETIME()
             OUTPUT inserted.Id
             WHERE KbKey = @k AND DriveItemId = @item;
            """;

        var id = await db.ScalarAsync<long?>(update, ct, parameters());
        if (id is not null) return id.Value;

        try
        {
            return (await db.ScalarAsync<long?>("""
                INSERT INTO docs.Documents (KbKey, DriveItemId, ParentItemId, FileName, FolderPath, WebUrl, ETag, SizeBytes, SourceModifiedUtc, Status, StatusReason)
                OUTPUT inserted.Id
                VALUES (@k, @item, @parent, @name, @folder, @url, @tag, @size, @modified, @status, @reason);
                """, ct, parameters()))!.Value;
        }
        catch (SqlException ex) when (ex.Number is UniqueViolation or DuplicateKey)
        {
            return (await db.ScalarAsync<long?>(update, ct, parameters()))!.Value;
        }
    }

    /// <summary>Marks a document deleted. Its passages must already be gone from the index; IndexedETag is cleared so a restore re-indexes it.</summary>
    public async Task MarkDeletedAsync(long id, string reason, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
        await ExecuteAsync(connection, tx, "DELETE FROM docs.Chunks WHERE DocumentId = @id;", ct, P("@id", id));
        await ExecuteAsync(connection, tx, """
            UPDATE docs.Documents SET Status = 'Deleted', StatusReason = @r, IndexedETag = NULL, ChunkCount = 0, UpdatedUtc = SYSUTCDATETIME()
             WHERE Id = @id;
            """, ct, P("@id", id), P("@r", reason));
        await tx.CommitAsync(ct);
    }

    /// <summary>Documents waiting to be indexed, plus failed ones still under the retry limit, oldest first.</summary>
    public Task<List<DocsDocument>> GetWorkAsync(string kbKey, int maxFailures, CancellationToken ct) =>
        db.QueryAsync("""
            SELECT * FROM docs.Documents
             WHERE KbKey = @k AND (Status = 'Pending' OR (Status = 'Failed' AND FailureCount < @max AND ISNULL(ETag, N'') <> ISNULL(IndexedETag, N'')))
             ORDER BY UpdatedUtc;
            """, MapDocument, ct, P("@k", kbKey), P("@max", maxFailures));

    public Task SetPendingAsync(long id, CancellationToken ct) =>
        db.ExecuteAsync("UPDATE docs.Documents SET Status = 'Pending', StatusReason = N'Re-index requested', IndexedETag = NULL, FailureCount = 0, UpdatedUtc = SYSUTCDATETIME() WHERE Id = @id AND Status <> 'Deleted';",
            ct, P("@id", id));

    public Task SaveSkippedAsync(long id, string reason, CancellationToken ct) =>
        db.ExecuteAsync("UPDATE docs.Documents SET Status = 'Skipped', StatusReason = @r, UpdatedUtc = SYSUTCDATETIME() WHERE Id = @id;",
            ct, P("@id", id), P("@r", reason));

    public Task SaveFailedAsync(long id, string error, string? requestId, CancellationToken ct) =>
        db.ExecuteAsync("""
            UPDATE docs.Documents
               SET Status = 'Failed', LastError = @e, ExtractRequestId = ISNULL(@req, ExtractRequestId),
                   FailureCount = FailureCount + 1, UpdatedUtc = SYSUTCDATETIME()
             WHERE Id = @id;
            """, ct, P("@id", id), Text("@e", error), P("@req", requestId));

    /// <summary>Saves the extraction and the passages, and marks the document indexed, in one transaction.</summary>
    public async Task SaveIndexedAsync(DocsDocument d, string markdown, IReadOnlyList<PageSpan> pages, IReadOnlyList<StoredChunk> chunks, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);

        await ExecuteAsync(connection, tx, "DELETE FROM docs.Chunks WHERE DocumentId = @id;", ct, P("@id", d.Id));
        foreach (var c in chunks)
        {
            await ExecuteAsync(connection, tx, """
                INSERT INTO docs.Chunks (ChunkId, DocumentId, KbKey, Ordinal, PageStart, PageEnd, Heading, Content, ContentHash, TokenEstimate, ModelNumbers)
                VALUES (@id, @doc, @k, @o, @ps, @pe, @h, @c, @hash, @tok, @mn);
                """, ct, P("@id", c.ChunkId), P("@doc", d.Id), P("@k", c.KbKey), P("@o", c.Ordinal), P("@ps", c.PageStart), P("@pe", c.PageEnd),
                P("@h", Truncate(c.Heading, 500)), Text("@c", c.Content), P("@hash", c.ContentHash), P("@tok", c.TokenEstimate), Text("@mn", c.ModelNumbers));
        }

        var spans = JsonSerializer.Serialize(pages.Select(p => new[] { p.PageNumber, p.Offset, p.Length }));
        var contentUpdated = await ExecuteAsync(connection, tx, """
            UPDATE docs.DocumentContent SET ExtractedETag = @tag, Markdown = @md, PageSpansJson = @spans, ExtractedUtc = SYSUTCDATETIME() WHERE DocumentId = @id;
            """, ct, P("@id", d.Id), P("@tag", d.ETag), Text("@md", markdown), Text("@spans", spans));
        if (contentUpdated == 0)
        {
            await ExecuteAsync(connection, tx, """
                INSERT INTO docs.DocumentContent (DocumentId, ExtractedETag, Markdown, PageSpansJson) VALUES (@id, @tag, @md, @spans);
                """, ct, P("@id", d.Id), P("@tag", d.ETag), Text("@md", markdown), Text("@spans", spans));
        }

        await ExecuteAsync(connection, tx, """
            UPDATE docs.Documents
               SET Status = 'Indexed', StatusReason = NULL, IndexedETag = @tag, Title = @title, PageCount = @pages, EmptyPageCount = @emptyCount,
                   EmptyPages = @empty, TableCount = @tables, ChunkCount = @chunks, ModelNumbers = @mn, ExtractModel = @model,
                   ExtractRequestId = @req, ExtractCostUsd = @cost, EmbeddingTokens = @emb, LastIndexedUtc = SYSUTCDATETIME(),
                   LastError = NULL, FailureCount = 0, UpdatedUtc = SYSUTCDATETIME()
             WHERE Id = @id;
            """, ct, P("@id", d.Id), P("@tag", d.ETag), P("@title", Truncate(d.Title, 500)), P("@pages", d.PageCount), P("@emptyCount", d.EmptyPageCount), Text("@empty", d.EmptyPages),
            P("@tables", d.TableCount), P("@chunks", chunks.Count), Text("@mn", d.ModelNumbers), P("@model", d.ExtractModel),
            P("@req", d.ExtractRequestId), P("@cost", d.ExtractCostUsd), P("@emb", d.EmbeddingTokens));

        await tx.CommitAsync(ct);
    }

    /// <summary>The stored extraction for a document, if its content has not changed since: re-indexing then skips paying for extraction again.</summary>
    public async Task<(string Markdown, IReadOnlyList<PageSpan> Pages)?> GetContentAsync(long documentId, string? eTag, CancellationToken ct)
    {
        var row = await db.QuerySingleAsync("SELECT ExtractedETag, Markdown, PageSpansJson FROM docs.DocumentContent WHERE DocumentId = @id;",
            r => new { Tag = r.StrN("ExtractedETag"), Markdown = r.Str("Markdown"), Spans = r.Str("PageSpansJson") }, ct, P("@id", documentId));
        if (row is null || !string.Equals(row.Tag, eTag, StringComparison.Ordinal)) return null;

        var spans = JsonSerializer.Deserialize<int[][]>(row.Spans) ?? [];
        return (row.Markdown, spans.Select(s => new PageSpan(s[0], s[1], s[2])).ToList());
    }

    public Task<List<StoredChunk>> GetChunksAsync(long documentId, CancellationToken ct) =>
        db.QueryAsync("SELECT * FROM docs.Chunks WHERE DocumentId = @id ORDER BY Ordinal;", MapChunk, ct, P("@id", documentId));

    public async Task<Dictionary<string, StoredChunk>> GetChunksByIdAsync(IReadOnlyCollection<string> chunkIds, CancellationToken ct)
    {
        if (chunkIds.Count == 0) return [];
        var json = JsonSerializer.Serialize(chunkIds);
        var rows = await db.QueryAsync("""
            SELECT c.* FROM docs.Chunks c JOIN OPENJSON(@ids) j ON j.value = c.ChunkId;
            """, MapChunk, ct, Text("@ids", json));
        return rows.ToDictionary(c => c.ChunkId, StringComparer.Ordinal);
    }

    public Task<List<string>> GetChunkIdsAsync(long documentId, CancellationToken ct) =>
        db.QueryAsync("SELECT ChunkId FROM docs.Chunks WHERE DocumentId = @id;", r => r.Str("ChunkId"), ct, P("@id", documentId));

    public async Task<Dictionary<string, KbDocumentCounts>> GetCountsAsync(CancellationToken ct)
    {
        var rows = await db.QueryAsync("""
            SELECT KbKey,
                   SUM(CASE WHEN Status = 'Indexed' THEN 1 ELSE 0 END) AS Indexed,
                   SUM(CASE WHEN Status = 'Pending' THEN 1 ELSE 0 END) AS Pending,
                   SUM(CASE WHEN Status = 'Failed' THEN 1 ELSE 0 END) AS Failed,
                   SUM(CASE WHEN Status = 'Skipped' THEN 1 ELSE 0 END) AS Skipped,
                   SUM(CASE WHEN Status = 'Deleted' THEN 1 ELSE 0 END) AS Deleted,
                   SUM(CASE WHEN Status = 'Indexed' THEN ISNULL(ChunkCount, 0) ELSE 0 END) AS Chunks,
                   SUM(CASE WHEN Status = 'Indexed' THEN ISNULL(PageCount, 0) ELSE 0 END) AS Pages,
                   SUM(CASE WHEN Status = 'Indexed' THEN ISNULL(EmptyPageCount, 0) ELSE 0 END) AS EmptyPages
              FROM docs.Documents GROUP BY KbKey;
            """, r => new KbDocumentCounts(r.Str("KbKey"), r.Int("Indexed"), r.Int("Pending"), r.Int("Failed"), r.Int("Skipped"),
                r.Int("Deleted"), r.Int("Chunks"), r.Int("Pages"), r.Int("EmptyPages")), ct);
        return rows.ToDictionary(r => r.KbKey, StringComparer.OrdinalIgnoreCase);
    }

    private static DocsDocument MapDocument(SqlDataReader r) => new()
    {
        Id = r.Long("Id"),
        KbKey = r.Str("KbKey"),
        DriveItemId = r.Str("DriveItemId"),
        ParentItemId = r.StrN("ParentItemId"),
        FileName = r.Str("FileName"),
        Title = r.StrN("Title"),
        FolderPath = r.Str("FolderPath"),
        WebUrl = r.Str("WebUrl"),
        ETag = r.StrN("ETag"),
        SizeBytes = r.LongN("SizeBytes"),
        SourceModifiedUtc = r.DateN("SourceModifiedUtc"),
        Status = r.Str("Status"),
        StatusReason = r.StrN("StatusReason"),
        IndexedETag = r.StrN("IndexedETag"),
        PageCount = r.IntN("PageCount"),
        EmptyPageCount = r.IntN("EmptyPageCount"),
        EmptyPages = r.StrN("EmptyPages"),
        TableCount = r.IntN("TableCount"),
        ChunkCount = r.IntN("ChunkCount"),
        ModelNumbers = r.StrN("ModelNumbers"),
        ExtractModel = r.StrN("ExtractModel"),
        ExtractRequestId = r.StrN("ExtractRequestId"),
        ExtractCostUsd = r.DecN("ExtractCostUsd"),
        EmbeddingTokens = r.IntN("EmbeddingTokens"),
        LastIndexedUtc = r.DateN("LastIndexedUtc"),
        LastError = r.StrN("LastError"),
        FailureCount = r.Int("FailureCount"),
        UpdatedUtc = r.Date("UpdatedUtc")
    };

    private static StoredChunk MapChunk(SqlDataReader r) => new()
    {
        ChunkId = r.Str("ChunkId"),
        DocumentId = r.Long("DocumentId"),
        KbKey = r.Str("KbKey"),
        Ordinal = r.Int("Ordinal"),
        PageStart = r.Int("PageStart"),
        PageEnd = r.Int("PageEnd"),
        Heading = r.StrN("Heading"),
        Content = r.Str("Content"),
        ContentHash = r.Str("ContentHash"),
        TokenEstimate = r.Int("TokenEstimate"),
        ModelNumbers = r.StrN("ModelNumbers")
    };

    // ---- Ingest runs and events ----

    public async Task<long> StartRunAsync(string kbKey, string trigger, string? requestedBy, CancellationToken ct) =>
        (await db.ScalarAsync<long?>("""
            INSERT INTO docs.IngestRuns (KbKey, TriggerKind, RequestedBy, Status) OUTPUT inserted.Id VALUES (@k, @t, @by, 'Running');
            """, ct, P("@k", kbKey), P("@t", trigger), P("@by", requestedBy)))!.Value;

    public Task CompleteRunAsync(IngestRun run, CancellationToken ct) =>
        db.ExecuteAsync("""
            UPDATE docs.IngestRuns
               SET CompletedUtc = SYSUTCDATETIME(), Status = @status, FilesSeen = @seen, Added = @added, Changed = @changed,
                   Unchanged = @unchanged, Deleted = @deleted, Skipped = @skipped, Failed = @failed, PagesExtracted = @pages,
                   ExtractCostUsd = @extractCost, EmbeddingTokens = @embTokens, EmbeddingCostUsd = @embCost, Error = @error
             WHERE Id = @id;
            """, ct, P("@id", run.Id), P("@status", run.Status), P("@seen", run.FilesSeen), P("@added", run.Added), P("@changed", run.Changed),
            P("@unchanged", run.Unchanged), P("@deleted", run.Deleted), P("@skipped", run.Skipped), P("@failed", run.Failed),
            P("@pages", run.PagesExtracted), P("@extractCost", run.ExtractCostUsd), P("@embTokens", run.EmbeddingTokens),
            P("@embCost", run.EmbeddingCostUsd), Text("@error", run.Error));

    public Task AddEventAsync(IngestEvent e, CancellationToken ct) =>
        db.ExecuteAsync("""
            INSERT INTO docs.IngestEvents (RunId, KbKey, DocumentId, Level, EventType, Message, Detail, HttpStatus, RequestId)
            VALUES (@run, @k, @doc, @level, @type, @msg, @detail, @status, @req);
            """, ct, P("@run", e.RunId), P("@k", e.KbKey), P("@doc", e.DocumentId), P("@level", e.Level), P("@type", e.EventType),
            P("@msg", Truncate(e.Message, 2000)), Text("@detail", e.Detail), P("@status", e.HttpStatus), P("@req", Truncate(e.RequestId, 200)));

    public Task<List<IngestRun>> GetRunsAsync(string? kbKey, int top, CancellationToken ct) =>
        db.QueryAsync("SELECT TOP (@top) * FROM docs.IngestRuns WHERE (@k IS NULL OR KbKey = @k) ORDER BY StartedUtc DESC;", MapRun, ct,
            P("@top", top), P("@k", kbKey));

    public Task<IngestRun?> GetRunAsync(long id, CancellationToken ct) =>
        db.QuerySingleAsync("SELECT * FROM docs.IngestRuns WHERE Id = @id;", MapRun, ct, P("@id", id));

    public Task<List<IngestEvent>> GetEventsAsync(long? runId, long? documentId, int top, CancellationToken ct) =>
        db.QueryAsync("""
            SELECT TOP (@top) * FROM docs.IngestEvents
             WHERE (@run IS NULL OR RunId = @run) AND (@doc IS NULL OR DocumentId = @doc)
             ORDER BY CreatedUtc DESC, Id DESC;
            """, r => new IngestEvent
        {
            Id = r.Long("Id"),
            RunId = r.LongN("RunId"),
            KbKey = r.Str("KbKey"),
            DocumentId = r.LongN("DocumentId"),
            Level = r.Str("Level"),
            EventType = r.Str("EventType"),
            Message = r.Str("Message"),
            Detail = r.StrN("Detail"),
            HttpStatus = r.IntN("HttpStatus"),
            RequestId = r.StrN("RequestId"),
            CreatedUtc = r.Date("CreatedUtc")
        }, ct, P("@top", top), P("@run", runId), P("@doc", documentId));

    private static IngestRun MapRun(SqlDataReader r) => new()
    {
        Id = r.Long("Id"),
        KbKey = r.Str("KbKey"),
        TriggerKind = r.Str("TriggerKind"),
        RequestedBy = r.StrN("RequestedBy"),
        StartedUtc = r.Date("StartedUtc"),
        CompletedUtc = r.DateN("CompletedUtc"),
        Status = r.Str("Status"),
        FilesSeen = r.Int("FilesSeen"),
        Added = r.Int("Added"),
        Changed = r.Int("Changed"),
        Unchanged = r.Int("Unchanged"),
        Deleted = r.Int("Deleted"),
        Skipped = r.Int("Skipped"),
        Failed = r.Int("Failed"),
        PagesExtracted = r.Int("PagesExtracted"),
        ExtractCostUsd = r.Dec("ExtractCostUsd"),
        EmbeddingTokens = r.Long("EmbeddingTokens"),
        EmbeddingCostUsd = r.Dec("EmbeddingCostUsd"),
        Error = r.StrN("Error")
    };

    /// <summary>Removes ingest events older than the retention period. Runs and documents are kept: they are small and are the index's history.</summary>
    public Task<int> PurgeEventsAsync(DateTime olderThanUtc, CancellationToken ct) =>
        db.ExecuteAsync("DELETE TOP (5000) FROM docs.IngestEvents WHERE CreatedUtc < @t;", ct, P("@t", olderThanUtc));

    private static string? Truncate(string? value, int max) => value is null || value.Length <= max ? value : value[..max];
}
