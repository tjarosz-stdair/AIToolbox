namespace AIToolbox.Web.Docs;

public sealed class KnowledgeBase
{
    public string KbKey { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string ToolKey { get; set; } = string.Empty;
    public string SiteUrl { get; set; } = string.Empty;
    public string LibraryName { get; set; } = string.Empty;
    public string FolderPath { get; set; } = string.Empty;
    public string FileExtensions { get; set; } = ".pdf";
    public string? ModelNumberPattern { get; set; }
    public int SyncIntervalMinutes { get; set; } = 1440;
    public bool IsEnabled { get; set; }
    /// <summary>The SharePoint (Graph) External Resource this knowledge base syncs with; each Microsoft 365 tenant has its own.</summary>
    public int? GraphResourceId { get; set; }
    public string? SiteId { get; set; }
    public string? DriveId { get; set; }
    public string? FolderItemId { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }

    public IReadOnlyList<string> Extensions =>
        FileExtensions.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(e => e.StartsWith('.') ? e.ToLowerInvariant() : "." + e.ToLowerInvariant())
            .ToList();
}

public sealed class SyncState
{
    public string KbKey { get; set; } = string.Empty;
    public string? DeltaLink { get; set; }
    public DateTime? LastSyncStartedUtc { get; set; }
    public DateTime? LastSyncCompletedUtc { get; set; }
    public string? LastSyncStatus { get; set; }
    public DateTime? SyncRequestedUtc { get; set; }
    public bool FullResyncRequested { get; set; }
    public string? FoldersJson { get; set; }
}

public static class DocumentStatus
{
    public const string Pending = "Pending";
    public const string Indexed = "Indexed";
    public const string Failed = "Failed";
    public const string Skipped = "Skipped";
    public const string Deleted = "Deleted";
}

public sealed class DocsDocument
{
    public long Id { get; set; }
    public string KbKey { get; set; } = string.Empty;
    public string DriveItemId { get; set; } = string.Empty;
    public string? ParentItemId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string? Title { get; set; }
    public string FolderPath { get; set; } = string.Empty;
    public string WebUrl { get; set; } = string.Empty;
    public string? ETag { get; set; }
    public long? SizeBytes { get; set; }
    public DateTime? SourceModifiedUtc { get; set; }
    public string Status { get; set; } = DocumentStatus.Pending;
    public string? StatusReason { get; set; }
    public string? IndexedETag { get; set; }
    public int? PageCount { get; set; }
    public int? EmptyPageCount { get; set; }
    public string? EmptyPages { get; set; }
    public int? TableCount { get; set; }
    public int? ChunkCount { get; set; }
    public string? ModelNumbers { get; set; }
    public string? ExtractModel { get; set; }
    public string? ExtractRequestId { get; set; }
    public decimal? ExtractCostUsd { get; set; }
    public int? EmbeddingTokens { get; set; }
    public DateTime? LastIndexedUtc { get; set; }
    public string? LastError { get; set; }
    public int FailureCount { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

public sealed class StoredChunk
{
    public string ChunkId { get; set; } = string.Empty;
    public long DocumentId { get; set; }
    public string KbKey { get; set; } = string.Empty;
    public int Ordinal { get; set; }
    public int PageStart { get; set; }
    public int PageEnd { get; set; }
    public string? Heading { get; set; }
    public string Content { get; set; } = string.Empty;
    public string ContentHash { get; set; } = string.Empty;
    public int TokenEstimate { get; set; }
    public string? ModelNumbers { get; set; }
}

public sealed class IngestRun
{
    public long Id { get; set; }
    public string KbKey { get; set; } = string.Empty;
    public string TriggerKind { get; set; } = string.Empty;
    public string? RequestedBy { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }
    public string Status { get; set; } = "Running";
    public int FilesSeen { get; set; }
    public int Added { get; set; }
    public int Changed { get; set; }
    public int Unchanged { get; set; }
    public int Deleted { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }
    public int PagesExtracted { get; set; }
    public decimal ExtractCostUsd { get; set; }
    public long EmbeddingTokens { get; set; }
    public decimal EmbeddingCostUsd { get; set; }
    public string? Error { get; set; }
}

public sealed class IngestEvent
{
    public long Id { get; set; }
    public long? RunId { get; set; }
    public string KbKey { get; set; } = string.Empty;
    public long? DocumentId { get; set; }
    public string Level { get; set; } = "Info";
    public string EventType { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? Detail { get; set; }
    public int? HttpStatus { get; set; }
    public string? RequestId { get; set; }
    public DateTime CreatedUtc { get; set; }
}

public sealed record KbDocumentCounts(string KbKey, int Indexed, int Pending, int Failed, int Skipped, int Deleted, int Chunks, int Pages, int EmptyPages);
