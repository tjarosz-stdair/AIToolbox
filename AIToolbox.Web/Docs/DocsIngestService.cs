using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace AIToolbox.Web.Docs;

public static class SyncTrigger
{
    public const string Scheduled = "Scheduled";
    public const string Manual = "Manual";
    public const string FullResync = "FullResync";
}

/// <summary>
/// Brings one knowledge base's index up to date with its SharePoint folder:
/// <list type="number">
/// <item>Asks Graph for every change since the last sync (or every item, on a first or full sync).</item>
/// <item>Places each change inside or outside the knowledge base by its parent folder, since SharePoint's delta gives no paths.</item>
/// <item>Removes deleted and moved-out documents from the index; marks new and changed ones for indexing.</item>
/// <item>Indexes each pending document: download, extract (skipped when the stored extraction is still current), chunk, embed, upload.</item>
/// </list>
/// Every step is written to docs.IngestRuns / docs.IngestEvents so a missing or failed document can be explained later.
/// </summary>
public sealed class DocsIngestService(
    DocsRepository repository,
    DocsResources resources,
    GraphDriveClient graph,
    LayoutExtractor extractor,
    EmbeddingClient embeddings,
    DocsSearchIndex searchIndex,
    IOptions<DocsOptions> options,
    ILogger<DocsIngestService> logger)
{
    private readonly DocsOptions _options = options.Value;

    /// <summary>Runs one sync of the knowledge base. Returns false if another sync of it is already running.</summary>
    public async Task<bool> SyncAsync(KnowledgeBase kb, string trigger, string? requestedBy, CancellationToken ct)
    {
        if (!await repository.TryClaimSyncAsync(kb.KbKey, TimeSpan.FromMinutes(_options.SyncStaleAfterMinutes), ct))
        {
            logger.LogInformation("Sync of {KbKey} skipped: another sync is running.", kb.KbKey);
            return false;
        }

        using var scope = logger.BeginScope(new Dictionary<string, object> { ["ToolKey"] = DocsTool.ToolKey, ["KbKey"] = kb.KbKey });
        var run = new IngestRun { KbKey = kb.KbKey, TriggerKind = trigger, RequestedBy = requestedBy };
        run.Id = await repository.StartRunAsync(kb.KbKey, trigger, requestedBy, ct);
        logger.LogInformation("Sync {RunId} of {KbKey} started ({Trigger}).", run.Id, kb.KbKey, trigger);

        try
        {
            var context = await PrepareAsync(kb, run, ct);
            var state = await repository.GetSyncStateAsync(kb.KbKey, ct) ?? new SyncState { KbKey = kb.KbKey };
            var full = trigger == SyncTrigger.FullResync || state.FullResyncRequested || state.DeltaLink is null || state.FoldersJson is null;

            DriveDelta delta;
            try
            {
                delta = await graph.GetDeltaAsync(context.Graph, context.Kb.DriveId!, full ? null : state.DeltaLink, ct);
            }
            catch (DeltaExpiredException ex)
            {
                await EventAsync(run, null, "Warning", "DeltaExpired", "SharePoint's change token expired; enumerating the whole library.", requestId: ex.RequestId, ct: ct);
                full = true;
                delta = await graph.GetDeltaAsync(context.Graph, context.Kb.DriveId!, null, ct);
            }

            await EventAsync(run, null, "Info", "DeltaFetched",
                $"{(full ? "Full" : "Incremental")} sync: {delta.Items.Count:N0} change(s) in {delta.PageCount} page(s).", ct: ct);

            var folders = full ? new Dictionary<string, FolderNode>(StringComparer.Ordinal) : ParseFolders(state.FoldersJson);
            await ApplyDeltaAsync(context, run, delta, folders, full, ct);
            await repository.SaveDeltaAsync(kb.KbKey, delta.DeltaLink, JsonSerializer.Serialize(folders), ct);

            await IndexPendingAsync(context, run, ct);

            run.Status = run.Failed > 0 ? "CompletedWithErrors" : "Succeeded";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            run.Status = "Failed";
            run.Error = "The sync was stopped because the app is shutting down; the next sync continues where it left off.";
        }
        catch (Exception ex)
        {
            run.Status = "Failed";
            run.Error = ex.Message;
            var (status, requestId) = Diagnostics(ex);
            logger.LogError(ex, "Sync {RunId} of {KbKey} failed.", run.Id, kb.KbKey);
            await EventAsync(run, null, "Error", "SyncFailed", ex.Message, ex.ToString(), status, requestId, CancellationToken.None);
        }
        finally
        {
            await repository.CompleteRunAsync(run, CancellationToken.None);
            await repository.CompleteSyncAsync(kb.KbKey, run.Status, CancellationToken.None);
            logger.LogInformation(
                "Sync {RunId} of {KbKey} finished {Status}: seen {Seen}, added {Added}, changed {Changed}, deleted {Deleted}, failed {Failed}, pages {Pages}, extract ${ExtractCost:0.00}, embedding tokens {Tokens}.",
                run.Id, kb.KbKey, run.Status, run.FilesSeen, run.Added, run.Changed, run.Deleted, run.Failed, run.PagesExtracted, run.ExtractCostUsd, run.EmbeddingTokens);
        }

        return true;
    }

    private sealed record SyncContext(KnowledgeBase Kb, GraphAppSettings Graph, DocumentIntelligenceSettings Extraction, EmbeddingSettings Embeddings, SearchSettings Search, ModelNumberExtractor ModelNumbers);

    private async Task<SyncContext> PrepareAsync(KnowledgeBase kb, IngestRun run, CancellationToken ct)
    {
        var graphApp = await resources.GetGraphAppAsync(kb, ct);
        var extraction = await resources.GetDocumentIntelligenceAsync(ct);
        var embedding = await resources.GetEmbeddingsAsync(ct);
        var search = await resources.GetSearchAsync(ct);
        await searchIndex.EnsureIndexAsync(search, embedding.Dimensions, ct);

        if (kb.DriveId is null || kb.FolderItemId is null)
        {
            var location = await graph.ResolveAsync(graphApp, kb.SiteUrl, kb.LibraryName, kb.FolderPath, ct);
            await repository.SaveResolvedLocationAsync(kb.KbKey, location, ct);
            kb.SiteId = location.SiteId;
            kb.DriveId = location.DriveId;
            kb.FolderItemId = location.FolderItemId;
            await EventAsync(run, null, "Info", "LocationResolved", $"Resolved {kb.SiteUrl} / {kb.LibraryName} / {kb.FolderPath}.", ct: ct);
        }

        ModelNumberExtractor modelNumbers;
        try
        {
            modelNumbers = new ModelNumberExtractor(kb.ModelNumberPattern);
        }
        catch (ArgumentException ex)
        {
            throw new DocsNotConfiguredException($"The knowledge base's model-number pattern is not a valid regular expression: {ex.Message}");
        }

        return new SyncContext(kb, graphApp, extraction, embedding, search, modelNumbers);
    }

    // ---- Applying changes ----

    public sealed record FolderNode(string? P, string N);

    private static Dictionary<string, FolderNode> ParseFolders(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new(StringComparer.Ordinal);
        return JsonSerializer.Deserialize<Dictionary<string, FolderNode>>(json) is { } map
            ? new Dictionary<string, FolderNode>(map, StringComparer.Ordinal)
            : new(StringComparer.Ordinal);
    }

    /// <summary>Whether a folder lies inside the knowledge base's folder, and its path relative to the library.</summary>
    public static bool TryGetPath(string? folderId, string rootId, string rootPath, IReadOnlyDictionary<string, FolderNode> folders, out string path)
    {
        var names = new List<string>();
        var current = folderId;
        for (var depth = 0; current is not null && depth < 200; depth++)
        {
            if (current == rootId)
            {
                names.Reverse();
                path = string.Join('/', new[] { rootPath.Trim('/') }.Concat(names).Where(n => n.Length > 0));
                return true;
            }

            if (!folders.TryGetValue(current, out var node)) break;
            names.Add(node.N);
            current = node.P;
        }

        path = string.Empty;
        return false;
    }

    private async Task ApplyDeltaAsync(SyncContext context, IngestRun run, DriveDelta delta, Dictionary<string, FolderNode> folders, bool full, CancellationToken ct)
    {
        var kb = context.Kb;
        var rootId = kb.FolderItemId!;
        var existing = (await repository.GetDocumentsAsync(kb.KbKey, ct)).ToDictionary(d => d.DriveItemId, StringComparer.Ordinal);
        var extensions = kb.Extensions;

        // Folders first, so a file's new parent is known whatever order Graph returned them in.
        foreach (var item in delta.Items.Where(i => i.IsFolder || (i.IsDeleted && folders.ContainsKey(i.Id))))
        {
            if (item.IsDeleted) folders.Remove(item.Id);
            else if (item.Id != rootId && item.ParentId is not null) folders[item.Id] = new FolderNode(item.ParentId, item.Name ?? string.Empty);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in delta.Items.Where(i => !i.IsFolder))
        {
            existing.TryGetValue(item.Id, out var known);

            if (item.IsDeleted)
            {
                if (known is not null && known.Status != DocumentStatus.Deleted)
                {
                    await RemoveAsync(context, run, known, "Deleted from SharePoint.", ct);
                }
                continue;
            }

            if (!item.IsFile) continue;

            if (!TryGetPath(item.ParentId, rootId, kb.FolderPath, folders, out var folderPath))
            {
                // Outside the knowledge base's folder: either never ours, or moved out of it.
                if (known is not null && known.Status != DocumentStatus.Deleted)
                {
                    await RemoveAsync(context, run, known, "Moved out of the knowledge base's folder.", ct);
                }
                continue;
            }

            seen.Add(item.Id);
            run.FilesSeen++;

            var name = item.Name ?? item.Id;
            var extension = Path.GetExtension(name).ToLowerInvariant();
            string? skipReason = null;
            if (!extensions.Contains(extension)) skipReason = $"File type '{extension}' is not indexed for this knowledge base.";
            else if (item.Size > _options.MaxFileBytes) skipReason = $"The file is {item.Size:N0} bytes, over the {_options.MaxFileBytes:N0}-byte limit.";

            var document = new DocsDocument
            {
                KbKey = kb.KbKey,
                DriveItemId = item.Id,
                ParentItemId = item.ParentId,
                FileName = name,
                FolderPath = folderPath,
                WebUrl = item.WebUrl ?? string.Empty,
                ETag = item.ContentTag,
                SizeBytes = item.Size,
                SourceModifiedUtc = item.LastModifiedUtc
            };

            var metadataChanged = known is not null
                && (known.FileName != document.FileName || known.FolderPath != document.FolderPath || known.WebUrl != document.WebUrl);

            if (skipReason is not null)
            {
                document.Status = DocumentStatus.Skipped;
                document.StatusReason = skipReason;
                run.Skipped++;
                if (known?.IndexedETag is not null)
                {
                    await RemoveFromIndexAsync(context, known, ct);
                }
            }
            else if (known is { Status: DocumentStatus.Indexed } && known.IndexedETag == document.ETag && !metadataChanged)
            {
                document.Status = DocumentStatus.Indexed;
                run.Unchanged++;
            }
            else if (known is { Status: DocumentStatus.Failed } && known.ETag == document.ETag && !metadataChanged)
            {
                // Still failing on unchanged content; IndexPendingAsync retries it while under the retry limit.
                document.Status = DocumentStatus.Failed;
                document.StatusReason = known.StatusReason;
                run.Unchanged++;
            }
            else
            {
                document.Status = DocumentStatus.Pending;
                document.StatusReason = known is null || known.Status == DocumentStatus.Deleted ? "New"
                    : known.IndexedETag == document.ETag && metadataChanged ? "Renamed or moved"
                    : "Content changed";
                if (known is null || known.Status == DocumentStatus.Deleted) run.Added++; else run.Changed++;
            }

            await repository.UpsertDocumentAsync(document, ct);
        }

        // Documents the delta did not mention can still have left: a full sync lists everything, so anything unseen is gone;
        // an incremental sync can report only a folder's deletion or move, so re-check every document's folder.
        foreach (var known in existing.Values.Where(d => d.Status != DocumentStatus.Deleted && !seen.Contains(d.DriveItemId)))
        {
            if (delta.Items.Any(i => i.Id == known.DriveItemId)) continue;

            if (full)
            {
                await RemoveAsync(context, run, known, "No longer in the knowledge base's folder (full sync).", ct);
            }
            else if (!TryGetPath(known.ParentItemId, rootId, kb.FolderPath, folders, out _))
            {
                await RemoveAsync(context, run, known, "Its folder was deleted or moved out of the knowledge base.", ct);
            }
        }
    }

    private async Task RemoveAsync(SyncContext context, IngestRun run, DocsDocument document, string reason, CancellationToken ct)
    {
        await RemoveFromIndexAsync(context, document, ct);
        await repository.MarkDeletedAsync(document.Id, reason, ct);
        run.Deleted++;
        await EventAsync(run, document.Id, "Info", "Removed", $"{document.FileName}: {reason}", ct: ct);
    }

    private async Task RemoveFromIndexAsync(SyncContext context, DocsDocument document, CancellationToken ct)
    {
        var chunkIds = await repository.GetChunkIdsAsync(document.Id, ct);
        await searchIndex.DeleteDocumentAsync(context.Search, context.Kb.KbKey, document.Id, chunkIds, ct);
    }

    // ---- Indexing ----

    private async Task IndexPendingAsync(SyncContext context, IngestRun run, CancellationToken ct)
    {
        var work = await repository.GetWorkAsync(context.Kb.KbKey, _options.MaxDocumentAttempts, ct);
        if (work.Count == 0) return;

        await EventAsync(run, null, "Info", "IndexingStarted", $"{work.Count:N0} document(s) to index.", ct: ct);
        var statsLock = new object();
        var lastHeartbeat = DateTime.UtcNow;

        await Parallel.ForEachAsync(work, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(_options.MaxConcurrentDocuments, 1, 16), CancellationToken = ct },
            async (document, token) =>
            {
                var outcome = await IndexDocumentAsync(context, run, document, token);
                lock (statsLock)
                {
                    run.PagesExtracted += outcome.PagesExtracted;
                    run.ExtractCostUsd += outcome.ExtractCost;
                    run.EmbeddingTokens += outcome.EmbeddingTokens;
                    run.EmbeddingCostUsd += outcome.EmbeddingTokens * _options.EmbeddingUsdPerMillionTokens / 1_000_000m;
                    if (outcome.Failed) run.Failed++;
                    if (outcome.Skipped) run.Skipped++;
                }

                if (DateTime.UtcNow - lastHeartbeat > TimeSpan.FromMinutes(1))
                {
                    lastHeartbeat = DateTime.UtcNow;
                    await repository.HeartbeatSyncAsync(context.Kb.KbKey, token);
                }
            });
    }

    private sealed record DocumentOutcome(bool Failed, bool Skipped, int PagesExtracted, decimal ExtractCost, int EmbeddingTokens);

    private async Task<DocumentOutcome> IndexDocumentAsync(SyncContext context, IngestRun run, DocsDocument document, CancellationToken ct)
    {
        var kb = context.Kb;
        var stage = "download";
        try
        {
            string markdown;
            IReadOnlyList<PageSpan> pages;
            IReadOnlyList<int> emptyPages;
            int tableCount;
            string? title;
            var pagesExtracted = 0;
            var extractCost = 0m;
            var cached = await repository.GetContentAsync(document.Id, document.ETag, ct);

            if (cached is { } content)
            {
                // Same content as last time (a rename, a move, or a re-index): reuse the extraction instead of paying for it again.
                (markdown, pages) = content;
                emptyPages = ParseEmptyPages(document.EmptyPages);
                tableCount = document.TableCount ?? 0;
                title = document.Title;
                document.ExtractCostUsd = 0;
            }
            else
            {
                var pdf = await graph.DownloadAsync(context.Graph, kb.DriveId!, document.DriveItemId, _options.MaxFileBytes, ct);
                stage = "extraction";
                var extraction = await extractor.ExtractAsync(context.Extraction, pdf, ct);
                markdown = extraction.Markdown;
                pages = extraction.Pages;
                emptyPages = extraction.EmptyPages;
                tableCount = extraction.TableCount;
                title = extraction.Title;
                pagesExtracted = pages.Select(p => p.PageNumber).Distinct().Count();
                extractCost = pagesExtracted * _options.DocumentIntelligenceUsdPerThousandPages / 1000m;
                document.ExtractModel = extraction.ModelId;
                document.ExtractRequestId = extraction.OperationId;
                document.ExtractCostUsd = extractCost;
            }

            stage = "chunking";
            var drafts = new DocumentChunker().Chunk(markdown, pages);
            var pageCount = pages.Select(p => p.PageNumber).DefaultIfEmpty(0).Max();
            if (drafts.Count == 0)
            {
                if (document.IndexedETag is not null) await RemoveFromIndexAsync(context, document, ct);
                await repository.SaveSkippedAsync(document.Id, $"No text could be read from this file ({pageCount} page(s), all empty or unreadable).", ct);
                await EventAsync(run, document.Id, "Warning", "NoText", $"{document.FileName}: no text could be read; it is not searchable.", ct: ct);
                return new DocumentOutcome(false, true, pagesExtracted, extractCost, 0);
            }

            title = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(document.FileName) : title;
            var firstPageText = pages.Count == 0 ? string.Empty
                : SafeSlice(markdown, pages[0].Offset, pages[0].Length);
            var documentModelNumbers = context.ModelNumbers.Extract($"{Path.GetFileNameWithoutExtension(document.FileName)} {title} {firstPageText}");

            var chunks = drafts.Select(draft =>
            {
                var numbers = context.ModelNumbers.Extract(draft.Content).Union(documentModelNumbers).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();
                return (Draft: draft, ModelNumbers: numbers, Id: $"{kb.KbKey}-{document.Id}-{draft.Ordinal:D4}");
            }).ToList();

            stage = "embedding";
            var inputs = chunks.Select(c => Truncate($"{title}\n{c.Draft.Heading}\n\n{c.Draft.Content}", 30_000)).ToList();
            var vectors = await embeddings.EmbedAsync(context.Embeddings, inputs, ct);

            stage = "upload";
            var indexed = chunks.Select((c, i) => new IndexedChunk(
                c.Id, kb.KbKey, document.Id, document.FileName, title, document.FolderPath, c.Draft.Heading, c.Draft.Content,
                c.ModelNumbers, c.Draft.PageStart, c.Draft.PageEnd, document.WebUrl, Hash(c.Draft.Content), vectors.Vectors[i])).ToList();
            await searchIndex.UploadAsync(context.Search, indexed, ct);

            // Passages from the previous version that the new one no longer has (it got shorter).
            var previous = await repository.GetChunkIdsAsync(document.Id, ct);
            var stale = previous.Except(indexed.Select(c => c.ChunkId)).ToList();
            if (stale.Count > 0)
            {
                await searchIndex.DeleteChunksAsync(context.Search, stale, ct);
            }

            stage = "save";
            document.Title = title;
            document.PageCount = pageCount;
            document.EmptyPageCount = emptyPages.Count;
            document.EmptyPages = emptyPages.Count == 0 ? null : string.Join(",", emptyPages);
            document.TableCount = tableCount;
            document.ModelNumbers = documentModelNumbers.Count == 0 ? null : string.Join(" ", documentModelNumbers);
            document.EmbeddingTokens = vectors.TotalTokens;
            var stored = indexed.Select((c, i) => new StoredChunk
            {
                ChunkId = c.ChunkId,
                DocumentId = document.Id,
                KbKey = kb.KbKey,
                Ordinal = drafts[i].Ordinal,
                PageStart = c.PageStart,
                PageEnd = c.PageEnd,
                Heading = c.Heading,
                Content = c.Content,
                ContentHash = c.ContentHash,
                TokenEstimate = DocumentChunker.EstimateTokens(c.Content),
                ModelNumbers = string.Join(" ", c.ModelNumbers)
            }).ToList();
            await repository.SaveIndexedAsync(document, markdown, pages, stored, ct);

            var message = $"{document.FileName}: indexed {pageCount} page(s) into {stored.Count} passage(s), {tableCount} table(s)" +
                          (cached is null ? $", extraction ${extractCost:0.000}" : ", reused stored extraction") + ".";
            await EventAsync(run, document.Id, "Info", "Indexed", message, requestId: document.ExtractRequestId, ct: ct);
            if (emptyPages.Count > 0)
            {
                await EventAsync(run, document.Id, "Warning", "EmptyPages",
                    $"{document.FileName}: no text recovered on page(s) {string.Join(", ", emptyPages.Take(50))}{(emptyPages.Count > 50 ? ", ..." : string.Empty)}. Usually a poor scan; those pages are not searchable.",
                    ct: ct);
            }

            return new DocumentOutcome(false, false, pagesExtracted, extractCost, vectors.TotalTokens);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var (status, requestId) = Diagnostics(ex);
            logger.LogWarning(ex, "Indexing {FileName} failed at {Stage}.", document.FileName, stage);
            await repository.SaveFailedAsync(document.Id, $"Failed at {stage}: {ex.Message}", requestId, CancellationToken.None);
            await EventAsync(run, document.Id, "Error", $"Failed:{stage}", $"{document.FileName}: {stage} failed: {ex.Message}", ex.ToString(), status, requestId, CancellationToken.None);
            return new DocumentOutcome(true, false, 0, 0m, 0);
        }
    }

    private static IReadOnlyList<int> ParseEmptyPages(string? value) =>
        string.IsNullOrWhiteSpace(value) ? [] : value.Split(',').Select(v => int.TryParse(v, out var n) ? n : 0).Where(n => n > 0).ToList();

    private static string SafeSlice(string text, int offset, int length)
    {
        if (offset >= text.Length) return string.Empty;
        return text.Substring(offset, Math.Min(length, text.Length - offset));
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    public static string Hash(string content) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    private static (int? Status, string? RequestId) Diagnostics(Exception ex) => ex switch
    {
        GraphRequestException g => (g.HttpStatus, g.RequestId),
        ExtractionException e => (e.HttpStatus, e.RequestId),
        EmbeddingException m => (m.HttpStatus, m.RequestId),
        Azure.RequestFailedException r => (r.Status, r.GetRawResponse()?.Headers.TryGetValue("x-ms-request-id", out var id) == true ? id : null),
        _ => (null, null)
    };

    private Task EventAsync(IngestRun run, long? documentId, string level, string type, string message, string? detail = null,
        int? status = null, string? requestId = null, CancellationToken ct = default) =>
        repository.AddEventAsync(new IngestEvent
        {
            RunId = run.Id,
            KbKey = run.KbKey,
            DocumentId = documentId,
            Level = level,
            EventType = type,
            Message = message,
            Detail = detail,
            HttpStatus = status,
            RequestId = requestId
        }, ct);
}
