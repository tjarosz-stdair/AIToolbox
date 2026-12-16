using System.Diagnostics;
using System.Text.Json;
using AIToolbox.Web.Services;
using Microsoft.Extensions.AI;

namespace AIToolbox.Web.Docs;

/// <summary>
/// Sits between the tool-calling loop and the provider client and records every individual model call of a turn: tokens,
/// latency, finish reason, HTTP status, the provider's request id, and what the model said or asked for. A turn with three
/// searches makes four model calls; the turn totals alone would hide which one was slow, expensive, or went wrong.
/// </summary>
public sealed class RecordingChatClient(IChatClient inner, string providerName, string modelName, Action<ModelCallTrace> record) : DelegatingChatClient(inner)
{
    private int _iteration;

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var iteration = Interlocked.Increment(ref _iteration);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var response = await base.GetResponseAsync(messages, options, cancellationToken);
            record(new ModelCallTrace
            {
                Iteration = iteration,
                ProviderName = providerName,
                ModelName = response.ModelId ?? modelName,
                InputTokens = ToInt(response.Usage?.InputTokenCount),
                OutputTokens = ToInt(response.Usage?.OutputTokenCount),
                CachedInputTokens = ToInt(response.Usage?.CachedInputTokenCount),
                LatencyMs = (int)stopwatch.ElapsedMilliseconds,
                FinishReason = response.FinishReason?.Value,
                HttpStatus = response.AdditionalProperties?.TryGetValue(AiChatClient.HttpStatusProperty, out var status) == true ? status as int? : null,
                RequestId = response.AdditionalProperties?.TryGetValue(AiChatClient.RequestIdProperty, out var id) == true ? id as string : null,
                ResponseId = response.ResponseId,
                OutputJson = DescribeOutput(response)
            });
            return response;
        }
        catch (Exception ex)
        {
            record(new ModelCallTrace
            {
                Iteration = iteration,
                ProviderName = providerName,
                ModelName = modelName,
                LatencyMs = (int)stopwatch.ElapsedMilliseconds,
                HttpStatus = (ex as AiProviderRequestException)?.HttpStatus,
                RequestId = (ex as AiProviderRequestException)?.RequestId,
                Error = ex is OperationCanceledException ? "Cancelled or timed out." : ex.Message
            });
            throw;
        }
    }

    public static string DescribeOutput(ChatResponse response)
    {
        var parts = response.Messages.SelectMany(m => m.Contents).Select<AIContent, object?>(content => content switch
        {
            TextContent text => new { type = "text", text = text.Text },
            FunctionCallContent call => new { type = "tool_call", name = call.Name, arguments = call.Arguments },
            _ => new { type = content.GetType().Name }
        }).ToList();
        return JsonSerializer.Serialize(parts);
    }

    private static int? ToInt(long? value) => value is null ? null : (int)Math.Min(value.Value, int.MaxValue);
}
