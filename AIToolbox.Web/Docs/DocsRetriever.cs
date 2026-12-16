using System.Diagnostics;
using Microsoft.Extensions.Options;

namespace AIToolbox.Web.Docs;

public sealed record RetrievalResult(
    IReadOnlyList<SearchHit> Hits,
    string Mode,
    IReadOnlyList<string>? ModelNumberForms,
    int EmbeddingTokens,
    int LatencyMs);

/// <summary>
/// Runs searches against one knowledge base. The chatbot's search is keyword + vector with the semantic re-ranker. When a model
/// number is given, the search is first limited to passages tagged with that exact model number; if that finds nothing (the
/// documents may write it differently), it falls back to an unfiltered search, and the trace records that it did.
/// </summary>
public sealed class DocsRetriever(DocsResources resources, EmbeddingClient embeddings, DocsSearchIndex index, IOptions<DocsOptions> options)
{
    private readonly DocsOptions _options = options.Value;

    public async Task<RetrievalResult> SearchAsync(KnowledgeBase kb, string query, string? modelNumber, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var embedding = await resources.GetEmbeddingsAsync(ct);
        var search = await resources.GetSearchAsync(ct);

        var vector = await embeddings.EmbedAsync(embedding, [string.IsNullOrWhiteSpace(modelNumber) ? query : $"{modelNumber} {query}"], ct);
        var queryVector = vector.Vectors[0];
        var top = Math.Max(_options.SearchResultsLogged, _options.PassagesPerSearch);

        // A model number also goes into the keyword query, so it boosts matching passages even without the filter.
        var text = string.IsNullOrWhiteSpace(modelNumber) ? query : $"{query} {modelNumber}";
        var forms = string.IsNullOrWhiteSpace(modelNumber) ? null : ModelNumberExtractor.SearchForms(modelNumber);
        var mode = "hybrid-semantic";

        var (hits, _) = await index.SearchAsync(search, new SearchRequest(kb.KbKey, text, queryVector, forms, top), SearchMode.HybridSemantic, ct);
        if (forms is not null && hits.Count == 0)
        {
            mode = "hybrid-semantic (no passage tagged with that model number; searched without the filter)";
            forms = null;
            (hits, _) = await index.SearchAsync(search, new SearchRequest(kb.KbKey, text, queryVector, null, top), SearchMode.HybridSemantic, ct);
        }
        else if (forms is not null)
        {
            mode = "hybrid-semantic + model-number filter";
        }

        if (_options.TraceSubScores && hits.Count > 0)
        {
            hits = await AddSubScoresAsync(search, new SearchRequest(kb.KbKey, text, queryVector, forms, 50), hits, ct);
        }

        return new RetrievalResult(hits, mode, forms, vector.TotalTokens, (int)stopwatch.ElapsedMilliseconds);
    }

    /// <summary>
    /// Runs the same search as keyword-only and as vector-only, and notes where each result ranked in those. A passage that ranks
    /// well on keywords but poorly on meaning (or the reverse) is the clue to why a search found or missed it.
    /// </summary>
    private async Task<IReadOnlyList<SearchHit>> AddSubScoresAsync(SearchSettings search, SearchRequest request, IReadOnlyList<SearchHit> hits, CancellationToken ct)
    {
        var keywordTask = index.SearchAsync(search, request, SearchMode.Keyword, ct);
        var vectorTask = index.SearchAsync(search, request, SearchMode.Vector, ct);
        try
        {
            await Task.WhenAll(keywordTask, vectorTask);
        }
        catch (Exception)
        {
            // The sub-scores are for troubleshooting only; the answer must not depend on them.
            return hits;
        }

        var keyword = keywordTask.Result.Hits.ToDictionary(h => h.ChunkId, StringComparer.Ordinal);
        var vector = vectorTask.Result.Hits.ToDictionary(h => h.ChunkId, StringComparer.Ordinal);
        return hits.Select(h => h with
        {
            KeywordRank = keyword.TryGetValue(h.ChunkId, out var k) ? k.Rank : null,
            KeywordScore = k?.Score,
            VectorRank = vector.TryGetValue(h.ChunkId, out var v) ? v.Rank : null,
            VectorScore = v?.Score
        }).ToList();
    }

    /// <summary>For the admin search tester: the same query in each search mode, side by side.</summary>
    public async Task<(IReadOnlyDictionary<SearchMode, IReadOnlyList<SearchHit>> Results, int EmbeddingTokens)> CompareAsync(
        KnowledgeBase kb, string query, string? modelNumber, int top, CancellationToken ct)
    {
        var embedding = await resources.GetEmbeddingsAsync(ct);
        var search = await resources.GetSearchAsync(ct);
        var vector = await embeddings.EmbedAsync(embedding, [string.IsNullOrWhiteSpace(modelNumber) ? query : $"{modelNumber} {query}"], ct);
        var text = string.IsNullOrWhiteSpace(modelNumber) ? query : $"{query} {modelNumber}";
        var forms = string.IsNullOrWhiteSpace(modelNumber) ? null : ModelNumberExtractor.SearchForms(modelNumber);
        var request = new SearchRequest(kb.KbKey, text, vector.Vectors[0], forms, top);

        var results = new Dictionary<SearchMode, IReadOnlyList<SearchHit>>();
        foreach (var mode in new[] { SearchMode.HybridSemantic, SearchMode.Keyword, SearchMode.Vector })
        {
            results[mode] = (await index.SearchAsync(search, request, mode, ct)).Hits;
        }

        return (results, vector.TotalTokens);
    }
}
