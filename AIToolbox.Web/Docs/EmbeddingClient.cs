using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIToolbox.Web.Docs;

public sealed record EmbeddingBatch(IReadOnlyList<float[]> Vectors, int TotalTokens);

/// <summary>An embedding call failed; carries the HTTP status and request id.</summary>
public sealed class EmbeddingException(string message, int? httpStatus, string? requestId) : Exception(message)
{
    public int? HttpStatus { get; } = httpStatus;
    public string? RequestId { get; } = requestId;
}

/// <summary>
/// Turns passages and questions into vectors with an Azure OpenAI embedding deployment (REST, so no extra SDK).
/// Throttling (429) is retried after the Retry-After the service sends.
/// </summary>
public sealed class EmbeddingClient(IHttpClientFactory httpClientFactory, ILogger<EmbeddingClient> logger)
{
    public const string HttpClientName = "DocsEmbeddings";
    private const string ApiVersion = "2024-10-21";
    private const int BatchSize = 16;
    private const int MaxAttempts = 6;

    public async Task<EmbeddingBatch> EmbedAsync(EmbeddingSettings settings, IReadOnlyList<string> inputs, CancellationToken ct)
    {
        var vectors = new List<float[]>(inputs.Count);
        var tokens = 0;
        for (var start = 0; start < inputs.Count; start += BatchSize)
        {
            var batch = inputs.Skip(start).Take(BatchSize).ToList();
            var (batchVectors, batchTokens) = await EmbedBatchAsync(settings, batch, ct);
            vectors.AddRange(batchVectors);
            tokens += batchTokens;
        }

        return new EmbeddingBatch(vectors, tokens);
    }

    private async Task<(List<float[]> Vectors, int Tokens)> EmbedBatchAsync(EmbeddingSettings settings, List<string> inputs, CancellationToken ct)
    {
        var url = new Uri(settings.Endpoint, $"openai/deployments/{Uri.EscapeDataString(settings.Deployment)}/embeddings?api-version={ApiVersion}");
        var body = new JsonObject
        {
            ["input"] = new JsonArray(inputs.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()),
            ["dimensions"] = settings.Dimensions
        }.ToJsonString();

        var client = httpClientFactory.CreateClient(HttpClientName);
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("api-key", settings.Key);

            using var response = await client.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            var requestId = response.Headers.TryGetValues("apim-request-id", out var ids) ? ids.FirstOrDefault()
                : response.Headers.TryGetValues("x-request-id", out var xids) ? xids.FirstOrDefault() : null;

            if ((int)response.StatusCode is 429 or 503 && attempt < MaxAttempts)
            {
                var wait = RetryAfter(response.Headers.RetryAfter, attempt);
                logger.LogInformation("Embedding request throttled ({Status}, request {RequestId}); waiting {Wait}.", (int)response.StatusCode, requestId, wait);
                await Task.Delay(wait, ct);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new EmbeddingException(
                    $"Embedding request failed: {(int)response.StatusCode} {(text.Length > 500 ? text[..500] : text)}",
                    (int)response.StatusCode, requestId);
            }

            using var doc = JsonDocument.Parse(text);
            var vectors = doc.RootElement.GetProperty("data").EnumerateArray()
                .OrderBy(d => d.GetProperty("index").GetInt32())
                .Select(d => d.GetProperty("embedding").EnumerateArray().Select(v => v.GetSingle()).ToArray())
                .ToList();
            var tokens = doc.RootElement.TryGetProperty("usage", out var usage) && usage.TryGetProperty("total_tokens", out var t) ? t.GetInt32() : 0;
            return (vectors, tokens);
        }
    }

    private static TimeSpan RetryAfter(RetryConditionHeaderValue? header, int attempt) =>
        header?.Delta is { } delta && delta < TimeSpan.FromMinutes(2) ? delta : TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, attempt)));
}
