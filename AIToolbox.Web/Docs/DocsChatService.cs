using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AIToolbox.Web.Data;
using AIToolbox.Web.Models;
using AIToolbox.Web.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace AIToolbox.Web.Docs;

public sealed record DocsTurnRequest(
    KnowledgeBase KnowledgeBase,
    string UserEmail,
    string Question,
    string Client,
    string? ClientVersion,
    /// <summary>False for evaluation and replay runs: a single question with no conversation history, saved nowhere but the trace.</summary>
    bool UseConversation = true,
    Guid? ReplayOfTurnId = null);

public sealed record DocsTurnResult(
    Guid TurnId,
    int? ConversationId,
    string Outcome,
    string AnswerMarkdown,
    IReadOnlyList<AnswerSource> Sources,
    string? ResetMessage,
    string? ErrorMessage,
    QueryTrace Trace)
{
    public bool Succeeded => ErrorMessage is null;
}

/// <summary>
/// Answers one question from one knowledge base. The model searches with <c>search_documents</c> (always filtered to this
/// knowledge base), answers citing passage labels, and <see cref="GroundingValidator"/> then decides what the user sees:
/// an answer that cites nothing real becomes "not found". Every model call, every search with its ranked results and scores,
/// and the validator's decision are collected into a <see cref="QueryTrace"/>; the caller saves it with <see cref="SaveTraceAsync"/>
/// after the answer has been sent, so logging never delays or breaks an answer.
/// </summary>
public sealed class DocsChatService(
    DocsRetriever retriever,
    DocsTraceRepository traces,
    IPlatformRepository platform,
    IAiProviderRepository providers,
    IConversationRepository conversations,
    IConversationUsageRollupRepository rollups,
    IAiChatClientFactory chatClientFactory,
    IOptions<DocsOptions> options,
    ILogger<DocsChatService> logger)
{
    private readonly DocsOptions _options = options.Value;

    public async Task<DocsTurnResult> AskAsync(DocsTurnRequest request, Func<ToolStepEvent, CancellationToken, Task>? onToolStep, CancellationToken ct)
    {
        var kb = request.KnowledgeBase;
        var stopwatch = Stopwatch.StartNew();
        var trace = new QueryTrace
        {
            TurnId = Guid.NewGuid(),
            KbKey = kb.KbKey,
            UserEmail = request.UserEmail,
            Client = request.Client,
            ClientVersion = request.ClientVersion,
            Question = request.Question,
            StartedUtc = DateTime.UtcNow,
            ReplayOfTurnId = request.ReplayOfTurnId
        };

        using var scope = logger.BeginScope(new Dictionary<string, object>
        {
            ["ToolKey"] = DocsTool.ToolKey, ["KbKey"] = kb.KbKey, ["CorrelationId"] = trace.TurnId, ["UserEmail"] = request.UserEmail
        });

        string? resetMessage = null;
        try
        {
            var tool = await platform.GetToolAsync(kb.ToolKey, ct);
            var provider = tool?.ActiveProviderId is { } providerId ? await providers.GetByIdAsync(providerId, ct) : null;
            if (provider is null || !provider.IsEnabled)
            {
                return Fail(trace, stopwatch, "No AI provider is set for this knowledge base. An admin needs to choose one for " +
                                              $"'{kb.ToolKey}' in Admin > Tools.", "No active, enabled AI provider for the tool.");
            }

            trace.ProviderId = provider.Id;
            trace.ProviderName = provider.DisplayName;
            trace.ModelName = provider.ModelName;

            var directive = await platform.GetActiveDirectiveAsync(kb.ToolKey, ct);
            trace.DirectiveId = directive?.Id;
            trace.DirectiveVersion = directive?.Version;
            var systemPrompt = DocsPrompts.Build(directive?.SystemPrompt, kb);

            // Conversation: the question and the final (validated) answers only. Passages are not kept between turns; each turn
            // searches afresh, so labels from an earlier turn can never be cited again.
            var history = new List<ChatMessage>();
            Conversation? conversation = null;
            var nextSequence = 0;
            if (request.UseConversation)
            {
                (conversation, resetMessage) = await GetConversationAsync(request.UserEmail, kb.KbKey, ct);
                trace.ConversationId = conversation.Id;
                var stored = await conversations.GetMessagesAsync(conversation.Id, ct);
                history.AddRange(stored.Select(ConversationMessageCodec.Deserialize));
                nextSequence = stored.Count == 0 ? 0 : stored[^1].Sequence + 1;
            }

            var userMessage = new ChatMessage(ChatRole.User, request.Question);
            var turnMessages = history.Append(userMessage).ToList();
            trace.MessagesJson = JsonSerializer.Serialize(turnMessages.Select(m => new { role = m.Role.Value, text = m.Text }));

            var search = new TurnSearch(kb, retriever, _options, trace, onToolStep);
            var calls = new List<ModelCallTrace>();
            var chatClient = chatClientFactory.Create(provider, onToolStep: null,
                wrapProviderClient: inner => new RecordingChatClient(inner, provider.DisplayName, provider.ModelName, call => { lock (calls) calls.Add(call); }));

            var chatOptions = new ChatOptions
            {
                Instructions = systemPrompt,
                Temperature = 0,
                Tools = [AIFunctionFactory.Create(search.SearchAsync, "search_documents", DocsPrompts.SearchToolDescription)]
            };

            ChatResponse response;
            try
            {
                response = await chatClient.GetResponseAsync(turnMessages, chatOptions, ct);
            }
            finally
            {
                lock (calls) trace.ModelCalls.AddRange(calls.OrderBy(c => c.Iteration));
                await PriceModelCallsAsync(provider, trace, ct);
            }

            // The answer is the model's last message. Text it wrote before a tool call ("Let me search...") is not the answer.
            var raw = response.Messages.LastOrDefault(m => m.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(m.Text))?.Text;
            var validation = GroundingValidator.Validate(raw, search.Issued);

            trace.Validation = new ValidationTrace
            {
                RawAnswer = raw,
                Classification = validation.Classification.ToString(),
                CitationsFoundJson = JsonSerializer.Serialize(validation.CitationsFound),
                CitationsRemovedJson = JsonSerializer.Serialize(new
                {
                    removed = validation.CitationsRemoved,
                    uncitedSentences = validation.UncitedSentenceCount,
                    passagesIssued = search.Issued.Count
                }),
                Replaced = validation.Classification == AnswerClassification.ValidatorReplaced,
                ReplacedReason = validation.ReplacedReason
            };
            trace.Outcome = validation.Classification switch
            {
                AnswerClassification.Answered => TurnOutcome.Answered,
                AnswerClassification.NotFound => TurnOutcome.NotFound,
                AnswerClassification.Clarifying => TurnOutcome.Clarifying,
                _ => TurnOutcome.ValidatorReplaced
            };

            var answer = validation.AnswerMarkdown;
            if (validation.Classification is AnswerClassification.NotFound or AnswerClassification.ValidatorReplaced)
            {
                answer += ClosestDocumentsNote(search.AllHits);
            }

            trace.FinalAnswer = answer;
            trace.SourcesJson = JsonSerializer.Serialize(validation.Sources);
            Finish(trace, stopwatch);

            if (conversation is not null)
            {
                await conversations.AppendMessageAsync(ConversationMessageCodec.Serialize(conversation.Id, userMessage, nextSequence++, null, null), ct);
                await conversations.AppendMessageAsync(ConversationMessageCodec.Serialize(conversation.Id,
                    new ChatMessage(ChatRole.Assistant, answer), nextSequence, provider.ModelName, provider.Id), ct);
                await conversations.RecordTurnAsync(conversation.Id, trace.InputTokens, trace.OutputTokens, ct);
            }

            await rollups.IncrementAsync(DateOnly.FromDateTime(DateTime.UtcNow), DocsTool.Surface, turnDelta: 1,
                tokensInDelta: trace.InputTokens, tokensOutDelta: trace.OutputTokens, estimatedCostUsdDelta: trace.CostUsd, cancellationToken: ct);

            logger.LogInformation(
                "Docs turn {TurnId} on {KbKey}: {Outcome} in {LatencyMs} ms, {ModelCalls} model call(s), {Searches} search(es), {InputTokens}+{OutputTokens} tokens, ${Cost:0.0000}.",
                trace.TurnId, kb.KbKey, trace.Outcome, trace.LatencyMs, trace.ModelCalls.Count, trace.Retrievals.Count, trace.InputTokens, trace.OutputTokens, trace.CostUsd);

            return new DocsTurnResult(trace.TurnId, trace.ConversationId, trace.Outcome, answer, validation.Sources, resetMessage, null, trace);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            trace.Outcome = TurnOutcome.Error;
            trace.ErrorDetail = "The client disconnected before the answer was ready.";
            Finish(trace, stopwatch);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Docs turn {TurnId} on {KbKey} failed.", trace.TurnId, kb.KbKey);
            await rollups.IncrementAsync(DateOnly.FromDateTime(DateTime.UtcNow), DocsTool.Surface, failureDelta: 1, cancellationToken: CancellationToken.None);
            var message = ex is DocsNotConfiguredException
                ? "Document search isn't fully set up yet. Please tell an administrator (reference " + trace.TurnId + ")."
                : "Something went wrong while answering. Please try again (reference " + trace.TurnId + ").";
            return Fail(trace, stopwatch, message, ex.ToString(), resetMessage);
        }
    }

    /// <summary>Saves the trace. Never throws: a logging failure must not reach the user, so it goes to the log file instead.</summary>
    public async Task SaveTraceAsync(QueryTrace trace)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await traces.SaveAsync(trace, timeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not save the trace for docs turn {TurnId} ({Outcome}). The user's answer was not affected.", trace.TurnId, trace.Outcome);
        }
    }

    public async Task<bool> ResetAsync(string userEmail, string kbKey, CancellationToken ct)
    {
        var conversation = await conversations.GetActiveConversationAsync(userEmail, DocsTool.Surface, kbKey, ct);
        if (conversation is null) return false;
        await conversations.CloseConversationAsync(conversation.Id, ConversationStatus.ClosedManual, ct);
        return true;
    }

    /// <summary>The active conversation's displayable turns, so a reopened panel shows where the user left off.</summary>
    public async Task<IReadOnlyList<(string Role, string Text)>> GetHistoryAsync(string userEmail, string kbKey, CancellationToken ct)
    {
        var conversation = await conversations.GetActiveConversationAsync(userEmail, DocsTool.Surface, kbKey, ct);
        if (conversation is null || DateTime.UtcNow - conversation.LastActiveUtc > TimeSpan.FromMinutes(_options.InactivityMinutes)) return [];
        var stored = await conversations.GetMessagesAsync(conversation.Id, ct);
        return stored.Select(ConversationMessageCodec.Deserialize)
            .Where(m => !string.IsNullOrWhiteSpace(m.Text))
            .Select(m => (m.Role.Value, m.Text))
            .ToList();
    }

    private async Task<(Conversation Conversation, string? ResetMessage)> GetConversationAsync(string userEmail, string kbKey, CancellationToken ct)
    {
        var conversation = await conversations.GetActiveConversationAsync(userEmail, DocsTool.Surface, kbKey, ct);
        string? reset = null;
        if (conversation is not null && conversation.UserTurnCount >= _options.TurnCap)
        {
            await conversations.CloseConversationAsync(conversation.Id, ConversationStatus.ClosedTurnCap, ct);
            reset = "This conversation reached its length limit, so a new one was started. Earlier questions are no longer in context.";
            conversation = null;
        }
        else if (conversation is not null && DateTime.UtcNow - conversation.LastActiveUtc > TimeSpan.FromMinutes(_options.InactivityMinutes))
        {
            await conversations.CloseConversationAsync(conversation.Id, ConversationStatus.ClosedInactivity, ct);
            conversation = null;
        }

        if (conversation is null)
        {
            var id = await conversations.CreateConversationAsync(new Conversation { Sub = userEmail, Surface = DocsTool.Surface, ContextKey = kbKey }, ct);
            await rollups.IncrementAsync(DateOnly.FromDateTime(DateTime.UtcNow), DocsTool.Surface, conversationDelta: 1, cancellationToken: ct);
            conversation = await conversations.GetByIdAsync(id, ct) ?? throw new InvalidOperationException("The new conversation could not be reloaded.");
        }

        return (conversation, reset);
    }

    private async Task PriceModelCallsAsync(AiProvider provider, QueryTrace trace, CancellationToken ct)
    {
        foreach (var call in trace.ModelCalls)
        {
            call.CostUsd = await platform.EstimateCostAsync(provider, call.InputTokens, call.OutputTokens, ct);
        }

        trace.InputTokens = trace.ModelCalls.Sum(c => c.InputTokens ?? 0);
        trace.OutputTokens = trace.ModelCalls.Sum(c => c.OutputTokens ?? 0);
        trace.EmbeddingTokens = trace.Retrievals.Sum(r => r.EmbeddingTokens ?? 0);
        trace.CostUsd = trace.ModelCalls.Sum(c => c.CostUsd ?? 0m)
                        + trace.EmbeddingTokens * _options.EmbeddingUsdPerMillionTokens / 1_000_000m;
    }

    /// <summary>For a not-found answer: the documents the search came closest with, so the user can look for themselves.</summary>
    private static string ClosestDocumentsNote(IReadOnlyList<SearchHit> hits)
    {
        var closest = hits
            .GroupBy(h => h.DocumentId)
            .Select(g => g.OrderBy(h => h.Rank).First())
            .OrderByDescending(h => h.RerankerScore ?? 0)
            .Take(3)
            .ToList();
        if (closest.Count == 0) return string.Empty;

        var builder = new StringBuilder("\n\nThe closest documents I checked:");
        foreach (var hit in closest)
        {
            var title = string.IsNullOrWhiteSpace(hit.Title) ? hit.FileName : hit.Title;
            // Angle brackets keep a URL containing parentheses or spaces intact as one link.
            builder.Append($"\n- [{EscapeMarkdown(title)}](<{hit.WebUrl.Replace(">", "%3E")}>) (p. {hit.PageStart})");
        }

        return builder.ToString();
    }

    private static string EscapeMarkdown(string value) => value.Replace("[", "\\[").Replace("]", "\\]");

    private static void Finish(QueryTrace trace, Stopwatch stopwatch)
    {
        trace.CompletedUtc = DateTime.UtcNow;
        trace.LatencyMs = (int)stopwatch.ElapsedMilliseconds;
    }

    private static DocsTurnResult Fail(QueryTrace trace, Stopwatch stopwatch, string userMessage, string detail, string? resetMessage = null)
    {
        trace.Outcome = TurnOutcome.Error;
        trace.ErrorDetail = detail;
        trace.FinalAnswer = userMessage;
        Finish(trace, stopwatch);
        return new DocsTurnResult(trace.TurnId, trace.ConversationId, TurnOutcome.Error, string.Empty, [], resetMessage, userMessage, trace);
    }

    /// <summary>
    /// The search tool for one turn. Labels (S1, S2, ...) run on across the turn's searches, and a passage found twice keeps its
    /// first label. Each search, with every ranked result and its scores, goes into the trace.
    /// </summary>
    private sealed class TurnSearch(KnowledgeBase kb, DocsRetriever retriever, DocsOptions options, QueryTrace trace, Func<ToolStepEvent, CancellationToken, Task>? onToolStep)
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, IssuedPassage> _byChunk = new(StringComparer.Ordinal);
        private readonly List<IssuedPassage> _issued = [];
        private readonly List<SearchHit> _allHits = [];
        private int _searches;

        public IReadOnlyList<IssuedPassage> Issued { get { lock (_gate) return _issued.ToList(); } }
        public IReadOnlyList<SearchHit> AllHits { get { lock (_gate) return _allHits.ToList(); } }

        public async Task<string> SearchAsync(
            [Description("What to look for, in plain words, e.g. 'number of inputs and outputs' or 'operating system requirements'.")] string query,
            [Description("A product model number if the question is about one, e.g. TV-UCXP683T. Leave empty otherwise.")] string? modelNumber = null,
            CancellationToken cancellationToken = default)
        {
            int sequence;
            lock (_gate)
            {
                sequence = ++_searches;
            }

            if (sequence > options.MaxSearchesPerTurn)
            {
                return $"Search limit reached ({options.MaxSearchesPerTurn} per question). Answer from the passages already returned, or reply [[NOT_FOUND]].";
            }

            if (onToolStep is not null)
            {
                var label = string.IsNullOrWhiteSpace(modelNumber) ? $"Searching the documents for \"{Shorten(query)}\"" : $"Searching for {modelNumber}";
                await onToolStep(new ToolStepEvent("search_documents", label), cancellationToken);
            }

            var retrieval = new RetrievalTrace { Sequence = sequence, QueryText = query ?? string.Empty, ModelNumberFilter = modelNumber, KbKey = kb.KbKey };
            try
            {
                var result = await retriever.SearchAsync(kb, query ?? string.Empty, modelNumber, cancellationToken);
                retrieval.SearchMode = result.Mode;
                retrieval.LatencyMs = result.LatencyMs;
                retrieval.EmbeddingTokens = result.EmbeddingTokens;
                retrieval.ResultCount = result.Hits.Count;

                var given = result.Hits.Take(options.PassagesPerSearch).ToList();
                var output = new StringBuilder();
                var logged = new List<object>();

                lock (_gate)
                {
                    _allHits.AddRange(result.Hits);
                    foreach (var hit in result.Hits)
                    {
                        string? label = null;
                        if (given.Contains(hit))
                        {
                            if (!_byChunk.TryGetValue(hit.ChunkId, out var passage))
                            {
                                passage = new IssuedPassage($"S{_issued.Count + 1}", hit.ChunkId, hit.DocumentId, hit.FileName, hit.Title, hit.WebUrl, hit.PageStart, hit.PageEnd, hit.Heading);
                                _byChunk[hit.ChunkId] = passage;
                                _issued.Add(passage);
                            }

                            label = passage.Label;
                            output.Append($"[{label}] Document: {hit.Title ?? hit.FileName} (file: {hit.FileName}), ")
                                .Append(hit.PageStart == hit.PageEnd ? $"page {hit.PageStart}" : $"pages {hit.PageStart}-{hit.PageEnd}")
                                .Append(string.IsNullOrWhiteSpace(hit.Heading) ? string.Empty : $", section: {hit.Heading}")
                                .Append('\n').Append(hit.Content).Append("\n---\n");
                        }

                        logged.Add(new
                        {
                            rank = hit.Rank,
                            label,
                            passedToModel = label is not null,
                            chunkId = hit.ChunkId,
                            documentId = hit.DocumentId,
                            fileName = hit.FileName,
                            pageStart = hit.PageStart,
                            pageEnd = hit.PageEnd,
                            heading = hit.Heading,
                            score = hit.Score,
                            rerankerScore = hit.RerankerScore,
                            keywordRank = hit.KeywordRank,
                            keywordScore = hit.KeywordScore,
                            vectorRank = hit.VectorRank,
                            vectorScore = hit.VectorScore,
                            contentHash = hit.ContentHash
                        });
                    }

                    retrieval.ResultsJson = JsonSerializer.Serialize(logged);
                    trace.Retrievals.Add(retrieval);
                }

                return given.Count == 0
                    ? "No passages matched this search. Try different words, or reply [[NOT_FOUND]] if the documents do not cover it."
                    : output.ToString();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                retrieval.Error = ex.Message;
                retrieval.SearchMode = "failed";
                lock (_gate) trace.Retrievals.Add(retrieval);
                // The model is told the search failed so it does not answer from memory; the not-found rule then applies.
                return "The search failed. Do not answer from memory; reply [[NOT_FOUND]].";
            }
        }

        private static string Shorten(string? value) =>
            string.IsNullOrEmpty(value) ? string.Empty : value.Length <= 60 ? value : value[..60] + "…";
    }
}
