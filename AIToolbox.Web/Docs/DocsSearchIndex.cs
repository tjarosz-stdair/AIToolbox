using System.Collections.Concurrent;
using System.Diagnostics;
using Azure;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using Azure.Search.Documents.Models;

namespace AIToolbox.Web.Docs;

/// <summary>A passage as stored in the search index.</summary>
public sealed record IndexedChunk(
    string ChunkId,
    string KbKey,
    long DocumentId,
    string FileName,
    string? Title,
    string FolderPath,
    string? Heading,
    string Content,
    IReadOnlyList<string> ModelNumbers,
    int PageStart,
    int PageEnd,
    string WebUrl,
    string ContentHash,
    float[] Vector);

public enum SearchMode
{
    /// <summary>Keyword and vector results merged, then re-ranked by the semantic ranker. What the chatbot uses.</summary>
    HybridSemantic,
    Hybrid,
    Keyword,
    Vector
}

/// <summary>One search result with every score available, for the trace and the search tester.</summary>
public sealed record SearchHit(
    int Rank,
    string ChunkId,
    long DocumentId,
    string FileName,
    string? Title,
    string? Heading,
    int PageStart,
    int PageEnd,
    string WebUrl,
    string ContentHash,
    string Content,
    double Score,
    double? RerankerScore)
{
    /// <summary>Where this passage ranked in a keyword-only search, and its score there (null: not in that search's top results).</summary>
    public int? KeywordRank { get; init; }
    public double? KeywordScore { get; init; }

    /// <summary>Where this passage ranked in a vector-only search, and its similarity score there.</summary>
    public int? VectorRank { get; init; }
    public double? VectorScore { get; init; }
}

public sealed record SearchRequest(string KbKey, string QueryText, float[]? QueryVector, IReadOnlyList<string>? ModelNumberForms, int Top);

/// <summary>
/// The Azure AI Search index holding every knowledge base's passages. One index serves all knowledge bases; every query is
/// filtered to one knowledge base by <c>kbKey</c>, and that filter is always built here from the caller's knowledge base,
/// never from model or client input. The index is created on first use.
/// </summary>
public sealed class DocsSearchIndex(ILogger<DocsSearchIndex> logger)
{
    public const string VectorProfile = "docs-vector-profile";
    public const string VectorAlgorithm = "docs-hnsw";
    public const string SemanticConfiguration = "docs-semantic";

    private readonly ConcurrentDictionary<string, bool> _ensured = new(StringComparer.OrdinalIgnoreCase);

    public async Task EnsureIndexAsync(SearchSettings settings, int dimensions, CancellationToken ct)
    {
        var cacheKey = $"{settings.Endpoint}|{settings.IndexName}|{dimensions}";
        if (_ensured.ContainsKey(cacheKey)) return;

        var indexClient = new SearchIndexClient(settings.Endpoint, new AzureKeyCredential(settings.Key));
        try
        {
            var existing = (await indexClient.GetIndexAsync(settings.IndexName, ct)).Value;
            var vectorField = existing.Fields.FirstOrDefault(f => f.Name == "contentVector");
            if (vectorField?.VectorSearchDimensions is { } existingDimensions && existingDimensions != dimensions)
            {
                throw new DocsNotConfiguredException(
                    $"The search index '{settings.IndexName}' holds {existingDimensions}-dimension vectors but the embedding resource is set to {dimensions}. " +
                    "Set the dimensions back, or use a new index name and run a full re-sync of every knowledge base.");
            }
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            logger.LogInformation("Creating search index {IndexName} ({Dimensions} dimensions).", settings.IndexName, dimensions);
            await indexClient.CreateIndexAsync(BuildIndex(settings.IndexName, dimensions), ct);
        }

        _ensured[cacheKey] = true;
    }

    private static SearchIndex BuildIndex(string name, int dimensions)
    {
        var index = new SearchIndex(name)
        {
            Fields =
            {
                new SimpleField("id", SearchFieldDataType.String) { IsKey = true, IsFilterable = true },
                new SimpleField("kbKey", SearchFieldDataType.String) { IsFilterable = true, IsFacetable = true },
                new SimpleField("documentId", SearchFieldDataType.Int64) { IsFilterable = true },
                new SearchableField("fileName") { IsFilterable = true },
                new SearchableField("title"),
                new SearchableField("folderPath") { IsFilterable = true },
                new SearchableField("heading"),
                new SearchableField("content") { AnalyzerName = LexicalAnalyzerName.EnMicrosoft },
                // Model numbers are matched whole: "TV-UCXP683T" must not also match "TV-UCXP683".
                new SearchableField("modelNumbers", collection: true) { IsFilterable = true, AnalyzerName = LexicalAnalyzerName.Keyword },
                new SimpleField("pageStart", SearchFieldDataType.Int32) { IsFilterable = true },
                new SimpleField("pageEnd", SearchFieldDataType.Int32) { IsFilterable = true },
                new SimpleField("webUrl", SearchFieldDataType.String),
                new SimpleField("contentHash", SearchFieldDataType.String),
                new VectorSearchField("contentVector", dimensions, VectorProfile)
            },
            VectorSearch = new VectorSearch
            {
                Algorithms = { new HnswAlgorithmConfiguration(VectorAlgorithm) },
                Profiles = { new VectorSearchProfile(VectorProfile, VectorAlgorithm) }
            },
            SemanticSearch = new SemanticSearch
            {
                Configurations =
                {
                    new SemanticConfiguration(SemanticConfiguration, new SemanticPrioritizedFields
                    {
                        TitleField = new SemanticField("heading"),
                        ContentFields = { new SemanticField("content") },
                        KeywordsFields = { new SemanticField("modelNumbers"), new SemanticField("title"), new SemanticField("fileName") }
                    })
                }
            }
        };
        return index;
    }

    public async Task UploadAsync(SearchSettings settings, IReadOnlyList<IndexedChunk> chunks, CancellationToken ct)
    {
        if (chunks.Count == 0) return;
        var client = Client(settings);
        foreach (var batch in chunks.Chunk(100))
        {
            var documents = batch.Select(c => new SearchDocument
            {
                ["id"] = c.ChunkId,
                ["kbKey"] = c.KbKey,
                ["documentId"] = c.DocumentId,
                ["fileName"] = c.FileName,
                ["title"] = c.Title,
                ["folderPath"] = c.FolderPath,
                ["heading"] = c.Heading,
                ["content"] = c.Content,
                ["modelNumbers"] = c.ModelNumbers.ToArray(),
                ["pageStart"] = c.PageStart,
                ["pageEnd"] = c.PageEnd,
                ["webUrl"] = c.WebUrl,
                ["contentHash"] = c.ContentHash,
                ["contentVector"] = c.Vector
            }).ToList();

            var response = await client.MergeOrUploadDocumentsAsync(documents, new IndexDocumentsOptions { ThrowOnAnyError = true }, ct);
            _ = response;
        }
    }

    /// <summary>Removes every passage of a document, including any the SQL mirror no longer lists.</summary>
    public async Task DeleteDocumentAsync(SearchSettings settings, string kbKey, long documentId, IEnumerable<string> knownChunkIds, CancellationToken ct)
    {
        var client = Client(settings);
        var ids = new HashSet<string>(knownChunkIds, StringComparer.Ordinal);

        var options = new SearchOptions
        {
            Filter = $"kbKey eq '{Escape(kbKey)}' and documentId eq {documentId}",
            Size = 1000,
            Select = { "id" }
        };
        var results = await client.SearchAsync<SearchDocument>("*", options, ct);
        await foreach (var result in results.Value.GetResultsAsync())
        {
            ids.Add((string)result.Document["id"]);
        }

        if (ids.Count == 0) return;
        foreach (var batch in ids.Chunk(500))
        {
            await client.DeleteDocumentsAsync("id", batch, new IndexDocumentsOptions { ThrowOnAnyError = false }, ct);
        }
    }

    /// <summary>Removes specific passages by id.</summary>
    public async Task DeleteChunksAsync(SearchSettings settings, IReadOnlyCollection<string> chunkIds, CancellationToken ct)
    {
        if (chunkIds.Count == 0) return;
        var client = Client(settings);
        foreach (var batch in chunkIds.Chunk(500))
        {
            await client.DeleteDocumentsAsync("id", batch, new IndexDocumentsOptions { ThrowOnAnyError = false }, ct);
        }
    }

    public async Task<(IReadOnlyList<SearchHit> Hits, long ElapsedMs)> SearchAsync(SearchSettings settings, SearchRequest request, SearchMode mode, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var client = Client(settings);

        var options = new SearchOptions
        {
            Size = request.Top,
            Filter = BuildFilter(request.KbKey, request.ModelNumberForms),
            Select = { "id", "documentId", "fileName", "title", "heading", "pageStart", "pageEnd", "webUrl", "contentHash", "content" }
        };

        var useText = mode is SearchMode.HybridSemantic or SearchMode.Hybrid or SearchMode.Keyword;
        var useVector = mode is SearchMode.HybridSemantic or SearchMode.Hybrid or SearchMode.Vector;

        if (useVector)
        {
            if (request.QueryVector is null) throw new ArgumentException("A vector search needs a query vector.", nameof(request));
            options.VectorSearch = new VectorSearchOptions
            {
                Queries = { new VectorizedQuery(request.QueryVector) { KNearestNeighborsCount = Math.Max(50, request.Top), Fields = { "contentVector" } } }
            };
        }

        if (mode == SearchMode.HybridSemantic)
        {
            options.QueryType = SearchQueryType.Semantic;
            options.SemanticSearch = new SemanticSearchOptions { SemanticConfigurationName = SemanticConfiguration };
        }

        var response = await client.SearchAsync<SearchDocument>(useText ? request.QueryText : null, options, ct);
        var hits = new List<SearchHit>();
        await foreach (var result in response.Value.GetResultsAsync())
        {
            var d = result.Document;
            hits.Add(new SearchHit(
                hits.Count + 1,
                (string)d["id"],
                Convert.ToInt64(d["documentId"]),
                d["fileName"] as string ?? string.Empty,
                d.TryGetValue("title", out var title) ? title as string : null,
                d.TryGetValue("heading", out var heading) ? heading as string : null,
                Convert.ToInt32(d["pageStart"]),
                Convert.ToInt32(d["pageEnd"]),
                d["webUrl"] as string ?? string.Empty,
                d["contentHash"] as string ?? string.Empty,
                d["content"] as string ?? string.Empty,
                result.Score ?? 0,
                result.SemanticSearch?.RerankerScore));
        }

        // The semantic ranker's order is the best one; without it, the service's own score order stands.
        if (mode == SearchMode.HybridSemantic)
        {
            hits = hits.OrderByDescending(h => h.RerankerScore ?? double.MinValue).ThenByDescending(h => h.Score)
                .Select((h, i) => h with { Rank = i + 1 }).ToList();
        }

        return (hits, stopwatch.ElapsedMilliseconds);
    }

    /// <summary>The knowledge-base filter, plus an exact model-number filter when one was asked for.</summary>
    public static string BuildFilter(string kbKey, IReadOnlyList<string>? modelNumberForms)
    {
        var filter = $"kbKey eq '{Escape(kbKey)}'";
        if (modelNumberForms is { Count: > 0 })
        {
            // search.in with '|' as the delimiter, since model numbers can contain commas but not pipes.
            var values = string.Join('|', modelNumberForms.Select(v => Escape(v.Replace("|", string.Empty))));
            filter += $" and modelNumbers/any(m: search.in(m, '{values}', '|'))";
        }

        return filter;
    }

    private static string Escape(string value) => value.Replace("'", "''");

    private static SearchClient Client(SearchSettings settings) =>
        new(settings.Endpoint, settings.IndexName, new AzureKeyCredential(settings.Key));
}
