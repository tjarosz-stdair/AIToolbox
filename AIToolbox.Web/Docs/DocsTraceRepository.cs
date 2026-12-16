using Microsoft.Data.SqlClient;
using static AIToolbox.Web.Docs.DocsDb;

namespace AIToolbox.Web.Docs;

public static class TurnOutcome
{
    public const string Answered = "Answered";
    public const string NotFound = "NotFound";
    public const string Clarifying = "Clarifying";
    public const string ValidatorReplaced = "ValidatorReplaced";
    public const string Error = "Error";
}

public static class TriageCause
{
    public const string NotIndexed = "NotIndexed";
    public const string NotRetrieved = "NotRetrieved";
    public const string ModelError = "ModelError";
    public const string ValidatorError = "ValidatorError";
    public const string Correct = "Correct";
    public const string Other = "Other";

    public static readonly IReadOnlyList<(string Value, string Label)> All =
    [
        (NotIndexed, "(a) Document not indexed / extraction failed"),
        (NotRetrieved, "(b) Indexed, but search didn't find the passage"),
        (ModelError, "(c) Passage found, model answered badly or refused"),
        (ValidatorError, "(d) Citation check removed a good answer"),
        (Correct, "Answer was actually correct"),
        (Other, "Other")
    ];
}

public sealed class ModelCallTrace
{
    public int Iteration { get; set; }
    public string? ProviderName { get; set; }
    public string? ModelName { get; set; }
    public int? InputTokens { get; set; }
    public int? OutputTokens { get; set; }
    public int? CachedInputTokens { get; set; }
    public decimal? CostUsd { get; set; }
    public int LatencyMs { get; set; }
    public string? FinishReason { get; set; }
    public int? HttpStatus { get; set; }
    public string? RequestId { get; set; }
    public string? ResponseId { get; set; }
    public string? OutputJson { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedUtc { get; set; }
}

public sealed class RetrievalTrace
{
    public int Sequence { get; set; }
    public string QueryText { get; set; } = string.Empty;
    public string? ModelNumberFilter { get; set; }
    public string KbKey { get; set; } = string.Empty;
    public string SearchMode { get; set; } = string.Empty;
    public int LatencyMs { get; set; }
    public int? EmbeddingTokens { get; set; }
    public int ResultCount { get; set; }
    public string ResultsJson { get; set; } = "[]";
    public string? Error { get; set; }
    public DateTime CreatedUtc { get; set; }
}

public sealed class ValidationTrace
{
    public string? RawAnswer { get; set; }
    public string Classification { get; set; } = string.Empty;
    public string? CitationsFoundJson { get; set; }
    public string? CitationsRemovedJson { get; set; }
    public bool Replaced { get; set; }
    public string? ReplacedReason { get; set; }
}

/// <summary>Everything recorded about one question: the turn, each model call, each search, and what the citation check did.</summary>
public sealed class QueryTrace
{
    public Guid TurnId { get; set; }
    public int? ConversationId { get; set; }
    public string KbKey { get; set; } = string.Empty;
    public string UserEmail { get; set; } = string.Empty;
    public string Client { get; set; } = "web";
    public string? ClientVersion { get; set; }
    public string Question { get; set; } = string.Empty;
    public int? ProviderId { get; set; }
    public string? ProviderName { get; set; }
    public string? ModelName { get; set; }
    public int? DirectiveId { get; set; }
    public int? DirectiveVersion { get; set; }
    public string? MessagesJson { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }
    public int? LatencyMs { get; set; }
    public string Outcome { get; set; } = TurnOutcome.Error;
    public string? ErrorDetail { get; set; }
    public string? FinalAnswer { get; set; }
    public string? SourcesJson { get; set; }
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public int EmbeddingTokens { get; set; }
    public decimal CostUsd { get; set; }
    public short? Feedback { get; set; }
    public string? FeedbackComment { get; set; }
    public DateTime? FeedbackUtc { get; set; }
    public string? TriageCause { get; set; }
    public string? TriageNotes { get; set; }
    public string? TriagedBy { get; set; }
    public DateTime? TriagedUtc { get; set; }
    public Guid? ReplayOfTurnId { get; set; }
    public int ModelCallCount { get; set; }
    public int SearchCallCount { get; set; }

    public List<ModelCallTrace> ModelCalls { get; } = [];
    public List<RetrievalTrace> Retrievals { get; } = [];
    public ValidationTrace? Validation { get; set; }
}

public sealed record TurnFilter(string? KbKey, string? UserEmail, string? Outcome, bool NegativeFeedbackOnly, bool UntriagedOnly, DateTime? FromUtc, DateTime? ToUtc, int Top = 200);

public sealed record UsageRow(DateTime Day, string KbKey, string UserEmail, string? ModelName, int Questions, int InputTokens, int OutputTokens, int EmbeddingTokens, decimal CostUsd, int NotFound, int Errors);

/// <summary>Stores and reads question traces. Saving is all-or-nothing per question, so a trace is never half-written.</summary>
public sealed class DocsTraceRepository(DocsDb db)
{
    public async Task SaveAsync(QueryTrace t, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);

        await ExecuteAsync(connection, tx, """
            INSERT INTO docs.QueryTurns
                (TurnId, ConversationId, KbKey, UserEmail, Client, ClientVersion, Question, ProviderId, ProviderName, ModelName,
                 DirectiveId, DirectiveVersion, MessagesJson, StartedUtc, CompletedUtc, LatencyMs, Outcome, ErrorDetail, FinalAnswer,
                 SourcesJson, ModelCallCount, SearchCallCount, InputTokens, OutputTokens, EmbeddingTokens, CostUsd, ReplayOfTurnId)
            VALUES
                (@id, @conv, @kb, @user, @client, @ver, @q, @pid, @pname, @model, @did, @dver, @msgs, @start, @end, @lat, @outcome,
                 @err, @answer, @sources, @mc, @sc, @in, @out, @emb, @cost, @replay);
            """, ct,
            P("@id", t.TurnId), P("@conv", t.ConversationId), P("@kb", t.KbKey), P("@user", t.UserEmail), P("@client", t.Client),
            P("@ver", t.ClientVersion), Text("@q", t.Question), P("@pid", t.ProviderId), P("@pname", t.ProviderName), P("@model", t.ModelName),
            P("@did", t.DirectiveId), P("@dver", t.DirectiveVersion), Text("@msgs", t.MessagesJson), P("@start", t.StartedUtc),
            P("@end", t.CompletedUtc), P("@lat", t.LatencyMs), P("@outcome", t.Outcome), Text("@err", t.ErrorDetail),
            Text("@answer", t.FinalAnswer), Text("@sources", t.SourcesJson), P("@mc", t.ModelCalls.Count), P("@sc", t.Retrievals.Count),
            P("@in", t.InputTokens), P("@out", t.OutputTokens), P("@emb", t.EmbeddingTokens), P("@cost", t.CostUsd), P("@replay", t.ReplayOfTurnId));

        foreach (var m in t.ModelCalls)
        {
            await ExecuteAsync(connection, tx, """
                INSERT INTO docs.QueryModelCalls
                    (TurnId, Iteration, ProviderName, ModelName, InputTokens, OutputTokens, CachedInputTokens, CostUsd, LatencyMs,
                     FinishReason, HttpStatus, RequestId, ResponseId, OutputJson, Error)
                VALUES (@id, @it, @pname, @model, @in, @out, @cached, @cost, @lat, @finish, @status, @req, @resp, @output, @err);
                """, ct,
                P("@id", t.TurnId), P("@it", m.Iteration), P("@pname", m.ProviderName), P("@model", m.ModelName), P("@in", m.InputTokens),
                P("@out", m.OutputTokens), P("@cached", m.CachedInputTokens), P("@cost", m.CostUsd), P("@lat", m.LatencyMs),
                P("@finish", m.FinishReason), P("@status", m.HttpStatus), P("@req", m.RequestId), P("@resp", m.ResponseId),
                Text("@output", m.OutputJson), Text("@err", m.Error));
        }

        foreach (var r in t.Retrievals)
        {
            await ExecuteAsync(connection, tx, """
                INSERT INTO docs.QueryRetrievals
                    (TurnId, Sequence, QueryText, ModelNumberFilter, KbKey, SearchMode, LatencyMs, EmbeddingTokens, ResultCount, ResultsJson, Error)
                VALUES (@id, @seq, @q, @mn, @kb, @mode, @lat, @emb, @count, @results, @err);
                """, ct,
                P("@id", t.TurnId), P("@seq", r.Sequence), P("@q", Truncate(r.QueryText, 2000)), P("@mn", Truncate(r.ModelNumberFilter, 200)),
                P("@kb", r.KbKey), P("@mode", r.SearchMode), P("@lat", r.LatencyMs), P("@emb", r.EmbeddingTokens), P("@count", r.ResultCount),
                Text("@results", r.ResultsJson), Text("@err", r.Error));
        }

        if (t.Validation is { } v)
        {
            await ExecuteAsync(connection, tx, """
                INSERT INTO docs.QueryValidation (TurnId, RawAnswer, Classification, CitationsFoundJson, CitationsRemovedJson, Replaced, ReplacedReason)
                VALUES (@id, @raw, @class, @found, @removed, @replaced, @reason);
                """, ct,
                P("@id", t.TurnId), Text("@raw", v.RawAnswer), P("@class", v.Classification), Text("@found", v.CitationsFoundJson),
                Text("@removed", v.CitationsRemovedJson), P("@replaced", v.Replaced), P("@reason", Truncate(v.ReplacedReason, 400)));
        }

        await tx.CommitAsync(ct);
    }

    /// <summary>Records a user's thumbs up/down. Only the person who asked can rate their own answer.</summary>
    public async Task<bool> SaveFeedbackAsync(Guid turnId, string userEmail, short value, string? comment, CancellationToken ct) =>
        await db.ExecuteAsync("""
            UPDATE docs.QueryTurns SET Feedback = @v, FeedbackComment = @c, FeedbackUtc = SYSUTCDATETIME()
             WHERE TurnId = @id AND UserEmail = @u;
            """, ct, P("@id", turnId), P("@u", userEmail), P("@v", value), P("@c", Truncate(comment, 2000))) == 1;

    public Task SaveTriageAsync(Guid turnId, string? cause, string? notes, string triagedBy, CancellationToken ct) =>
        db.ExecuteAsync("""
            UPDATE docs.QueryTurns SET TriageCause = @cause, TriageNotes = @notes, TriagedBy = @by, TriagedUtc = SYSUTCDATETIME() WHERE TurnId = @id;
            """, ct, P("@id", turnId), P("@cause", cause), P("@notes", Truncate(notes, 2000)), P("@by", triagedBy));

    public Task<List<QueryTrace>> ListAsync(TurnFilter f, CancellationToken ct) =>
        db.QueryAsync("""
            SELECT TOP (@top) * FROM docs.QueryTurns
             WHERE (@kb IS NULL OR KbKey = @kb)
               AND (@user IS NULL OR UserEmail = @user)
               AND (@outcome IS NULL OR Outcome = @outcome)
               AND (@neg = 0 OR Feedback = -1)
               AND (@untriaged = 0 OR TriageCause IS NULL)
               AND (@from IS NULL OR StartedUtc >= @from)
               AND (@to IS NULL OR StartedUtc < @to)
             ORDER BY StartedUtc DESC;
            """, MapTurn, ct,
            P("@top", Math.Clamp(f.Top, 1, 1000)), P("@kb", Blank(f.KbKey)), P("@user", Blank(f.UserEmail)), P("@outcome", Blank(f.Outcome)),
            P("@neg", f.NegativeFeedbackOnly), P("@untriaged", f.UntriagedOnly), P("@from", f.FromUtc), P("@to", f.ToUtc));

    /// <summary>The failure queue: thumbs-down answers and answers the citation check replaced, not yet triaged.</summary>
    public Task<List<QueryTrace>> FailureQueueAsync(string? kbKey, int top, CancellationToken ct) =>
        db.QueryAsync("""
            SELECT TOP (@top) * FROM docs.QueryTurns
             WHERE (@kb IS NULL OR KbKey = @kb) AND TriageCause IS NULL
               AND (Feedback = -1 OR Outcome IN ('ValidatorReplaced', 'Error'))
             ORDER BY StartedUtc DESC;
            """, MapTurn, ct, P("@top", top), P("@kb", Blank(kbKey)));

    public async Task<QueryTrace?> GetAsync(Guid turnId, CancellationToken ct)
    {
        var turn = await db.QuerySingleAsync("SELECT * FROM docs.QueryTurns WHERE TurnId = @id;", MapTurn, ct, P("@id", turnId));
        if (turn is null) return null;

        turn.ModelCalls.AddRange(await db.QueryAsync("SELECT * FROM docs.QueryModelCalls WHERE TurnId = @id ORDER BY Iteration, Id;", r => new ModelCallTrace
        {
            Iteration = r.Int("Iteration"),
            ProviderName = r.StrN("ProviderName"),
            ModelName = r.StrN("ModelName"),
            InputTokens = r.IntN("InputTokens"),
            OutputTokens = r.IntN("OutputTokens"),
            CachedInputTokens = r.IntN("CachedInputTokens"),
            CostUsd = r.DecN("CostUsd"),
            LatencyMs = r.Int("LatencyMs"),
            FinishReason = r.StrN("FinishReason"),
            HttpStatus = r.IntN("HttpStatus"),
            RequestId = r.StrN("RequestId"),
            ResponseId = r.StrN("ResponseId"),
            OutputJson = r.StrN("OutputJson"),
            Error = r.StrN("Error"),
            CreatedUtc = r.Date("CreatedUtc")
        }, ct, P("@id", turnId)));

        turn.Retrievals.AddRange(await db.QueryAsync("SELECT * FROM docs.QueryRetrievals WHERE TurnId = @id ORDER BY Sequence, Id;", r => new RetrievalTrace
        {
            Sequence = r.Int("Sequence"),
            QueryText = r.Str("QueryText"),
            ModelNumberFilter = r.StrN("ModelNumberFilter"),
            KbKey = r.Str("KbKey"),
            SearchMode = r.Str("SearchMode"),
            LatencyMs = r.Int("LatencyMs"),
            EmbeddingTokens = r.IntN("EmbeddingTokens"),
            ResultCount = r.Int("ResultCount"),
            ResultsJson = r.Str("ResultsJson"),
            Error = r.StrN("Error"),
            CreatedUtc = r.Date("CreatedUtc")
        }, ct, P("@id", turnId)));

        turn.Validation = await db.QuerySingleAsync("SELECT * FROM docs.QueryValidation WHERE TurnId = @id;", r => new ValidationTrace
        {
            RawAnswer = r.StrN("RawAnswer"),
            Classification = r.Str("Classification"),
            CitationsFoundJson = r.StrN("CitationsFoundJson"),
            CitationsRemovedJson = r.StrN("CitationsRemovedJson"),
            Replaced = r.Bool("Replaced"),
            ReplacedReason = r.StrN("ReplacedReason")
        }, ct, P("@id", turnId));

        return turn;
    }

    /// <summary>Questions, tokens and cost by day, knowledge base, user and model.</summary>
    public Task<List<UsageRow>> UsageAsync(DateTime fromUtc, DateTime toUtc, string? kbKey, CancellationToken ct) =>
        db.QueryAsync("""
            SELECT CAST(StartedUtc AS DATE) AS Day, KbKey, UserEmail, ModelName,
                   COUNT(*) AS Questions, SUM(InputTokens) AS InputTokens, SUM(OutputTokens) AS OutputTokens,
                   SUM(EmbeddingTokens) AS EmbeddingTokens, SUM(CostUsd) AS CostUsd,
                   SUM(CASE WHEN Outcome IN ('NotFound', 'ValidatorReplaced') THEN 1 ELSE 0 END) AS NotFound,
                   SUM(CASE WHEN Outcome = 'Error' THEN 1 ELSE 0 END) AS Errors
              FROM docs.QueryTurns
             WHERE StartedUtc >= @from AND StartedUtc < @to AND (@kb IS NULL OR KbKey = @kb) AND Client <> 'replay'
             GROUP BY CAST(StartedUtc AS DATE), KbKey, UserEmail, ModelName
             ORDER BY Day DESC, KbKey, UserEmail;
            """, r => new UsageRow((DateTime)r["Day"], r.Str("KbKey"), r.Str("UserEmail"), r.StrN("ModelName"), r.Int("Questions"),
                r.Int("InputTokens"), r.Int("OutputTokens"), r.Int("EmbeddingTokens"), r.Dec("CostUsd"), r.Int("NotFound"), r.Int("Errors")),
            ct, P("@from", fromUtc), P("@to", toUtc), P("@kb", Blank(kbKey)));

    /// <summary>Deletes traces older than the retention period, a batch at a time. Returns the number of questions removed.</summary>
    public async Task<int> PurgeAsync(DateTime olderThanUtc, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
        const string batch = """
            DECLARE @ids TABLE (TurnId UNIQUEIDENTIFIER PRIMARY KEY);
            INSERT INTO @ids SELECT TOP (1000) TurnId FROM docs.QueryTurns WHERE StartedUtc < @t;
            DELETE FROM docs.QueryModelCalls WHERE TurnId IN (SELECT TurnId FROM @ids);
            DELETE FROM docs.QueryRetrievals WHERE TurnId IN (SELECT TurnId FROM @ids);
            DELETE FROM docs.QueryValidation WHERE TurnId IN (SELECT TurnId FROM @ids);
            DELETE FROM docs.QueryTurns WHERE TurnId IN (SELECT TurnId FROM @ids);
            SELECT COUNT(*) FROM @ids;
            """;
        var removed = await ScalarAsync<int>(connection, tx, batch, ct, P("@t", olderThanUtc));
        await tx.CommitAsync(ct);
        return removed;
    }

    private static QueryTrace MapTurn(SqlDataReader r) => new()
    {
        TurnId = (Guid)r["TurnId"],
        ConversationId = r.IntN("ConversationId"),
        KbKey = r.Str("KbKey"),
        UserEmail = r.Str("UserEmail"),
        Client = r.Str("Client"),
        ClientVersion = r.StrN("ClientVersion"),
        Question = r.Str("Question"),
        ProviderId = r.IntN("ProviderId"),
        ProviderName = r.StrN("ProviderName"),
        ModelName = r.StrN("ModelName"),
        DirectiveId = r.IntN("DirectiveId"),
        DirectiveVersion = r.IntN("DirectiveVersion"),
        MessagesJson = r.StrN("MessagesJson"),
        StartedUtc = r.Date("StartedUtc"),
        CompletedUtc = r.DateN("CompletedUtc"),
        LatencyMs = r.IntN("LatencyMs"),
        Outcome = r.Str("Outcome"),
        ErrorDetail = r.StrN("ErrorDetail"),
        FinalAnswer = r.StrN("FinalAnswer"),
        SourcesJson = r.StrN("SourcesJson"),
        ModelCallCount = r.Int("ModelCallCount"),
        SearchCallCount = r.Int("SearchCallCount"),
        InputTokens = r.Int("InputTokens"),
        OutputTokens = r.Int("OutputTokens"),
        EmbeddingTokens = r.Int("EmbeddingTokens"),
        CostUsd = r.Dec("CostUsd"),
        Feedback = r.ShortN("Feedback"),
        FeedbackComment = r.StrN("FeedbackComment"),
        FeedbackUtc = r.DateN("FeedbackUtc"),
        TriageCause = r.StrN("TriageCause"),
        TriageNotes = r.StrN("TriageNotes"),
        TriagedBy = r.StrN("TriagedBy"),
        TriagedUtc = r.DateN("TriagedUtc"),
        ReplayOfTurnId = r.GuidN("ReplayOfTurnId")
    };

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string? Truncate(string? value, int max) => value is null || value.Length <= max ? value : value[..max];
}
