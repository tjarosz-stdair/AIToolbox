using System.Text.RegularExpressions;

namespace AIToolbox.Web.Docs;

/// <summary>A passage the model was given this turn, under the label it saw (S1, S2, ...).</summary>
public sealed record IssuedPassage(string Label, string ChunkId, long DocumentId, string FileName, string? DocumentTitle, string WebUrl, int PageStart, int PageEnd, string? Heading);

/// <summary>A source shown under an answer. <see cref="Number"/> is what the answer's [n] markers refer to.</summary>
public sealed record AnswerSource(int Number, string FileName, string? Title, string WebUrl, int PageStart, int PageEnd, string? Heading, IReadOnlyList<string> ChunkIds);

public enum AnswerClassification
{
    /// <summary>A factual answer with at least one valid citation.</summary>
    Answered,

    /// <summary>The model said the documents don't contain the answer.</summary>
    NotFound,

    /// <summary>The model asked the user to narrow the question.</summary>
    Clarifying,

    /// <summary>The model gave an answer with no valid citation; it was replaced with the not-found message.</summary>
    ValidatorReplaced
}

public sealed record RemovedCitation(string Label, string Reason);

public sealed record ValidationResult(
    AnswerClassification Classification,
    string AnswerMarkdown,
    IReadOnlyList<AnswerSource> Sources,
    IReadOnlyList<string> CitationsFound,
    IReadOnlyList<RemovedCitation> CitationsRemoved,
    int UncitedSentenceCount,
    string? ReplacedReason);

/// <summary>
/// Enforces "never guess, always cite" on the model's answer, in code rather than trusting the prompt:
/// <list type="number">
/// <item>Every citation must name a passage the search actually returned in this turn; any other citation is removed.</item>
/// <item>A factual answer left with no valid citation is replaced by the not-found message.</item>
/// <item>The sources under the answer are built only from the cited passages, never from links or names the model wrote.</item>
/// </list>
/// The model marks a not-found or clarifying reply with a tag on its first line (<see cref="NotFoundTag"/>, <see cref="ClarifyTag"/>),
/// so the decision does not depend on matching its wording.
/// </summary>
public static partial class GroundingValidator
{
    public const string NotFoundTag = "[[NOT_FOUND]]";
    public const string ClarifyTag = "[[CLARIFY]]";

    public const string NotFoundMessage =
        "I couldn't find the answer to that in the documents I have access to, so I won't guess. " +
        "Try rephrasing, or include the exact model number.";

    public static ValidationResult Validate(string? rawAnswer, IReadOnlyList<IssuedPassage> issued)
    {
        var text = (rawAnswer ?? string.Empty).Trim();

        if (text.Length == 0)
        {
            return Replaced("The model returned an empty answer.", [], []);
        }

        if (StartsWithTag(text, NotFoundTag, out var notFoundRest))
        {
            // Whatever the model wrote after the tag is not shown: a not-found reply must not carry uncited claims.
            _ = notFoundRest;
            return new ValidationResult(AnswerClassification.NotFound, NotFoundMessage, [], [], [], 0, null);
        }

        if (StartsWithTag(text, ClarifyTag, out var clarifyRest))
        {
            // A clarifying question may cite what it saw ("I found two controllers named ...") but needs no citation.
            var (clarifyText, clarifySources, clarifyFound, clarifyRemoved) = Renumber(clarifyRest, issued);
            return new ValidationResult(AnswerClassification.Clarifying, clarifyText, clarifySources, clarifyFound, clarifyRemoved, 0, null);
        }

        var (answer, sources, found, removed) = Renumber(text, issued);
        if (sources.Count == 0)
        {
            var reason = found.Count == 0
                ? "The answer had no citations."
                : "None of the answer's citations matched a passage returned in this turn.";
            return Replaced(reason, found, removed);
        }

        return new ValidationResult(AnswerClassification.Answered, answer, sources, found, removed, CountUncitedSentences(answer), null);
    }

    private static ValidationResult Replaced(string reason, IReadOnlyList<string> found, IReadOnlyList<RemovedCitation> removed) =>
        new(AnswerClassification.ValidatorReplaced, NotFoundMessage, [], found, removed, 0, reason);

    private static bool StartsWithTag(string text, string tag, out string rest)
    {
        // The tag may follow a stray blank line or be wrapped in bold by an over-eager model.
        var trimmed = text.TrimStart('*', ' ', '\n', '\r', '\t');
        if (trimmed.StartsWith(tag, StringComparison.OrdinalIgnoreCase))
        {
            rest = trimmed[tag.Length..].TrimStart('*').Trim();
            return true;
        }

        rest = text;
        return false;
    }

    /// <summary>
    /// Replaces each valid [S7]-style citation with a source number in order of first use ([1], [2], ...), drops invalid ones, and
    /// builds the source list. Two passages from the same page of the same document share one number.
    /// </summary>
    private static (string Text, IReadOnlyList<AnswerSource> Sources, IReadOnlyList<string> Found, IReadOnlyList<RemovedCitation> Removed)
        Renumber(string text, IReadOnlyList<IssuedPassage> issued)
    {
        var byLabel = issued
            .GroupBy(p => p.Label, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var found = new List<string>();
        var removed = new List<RemovedCitation>();

        // The model only ever sees S-labels, so a bare [3] it wrote is not a citation of anything; left in, it would look like one.
        text = NumberedCitationRegex().Replace(text, match =>
        {
            removed.Add(new RemovedCitation(match.Value, "Not a passage label; the model was only given S-labels."));
            return string.Empty;
        });

        var numberByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        var sources = new List<(int Number, IssuedPassage First, List<string> ChunkIds)>();

        var result = CitationGroupRegex().Replace(text, match =>
        {
            var numbers = new List<int>();
            foreach (var raw in match.Groups["labels"].Value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var label = raw.ToUpperInvariant();
                found.Add(label);
                if (!byLabel.TryGetValue(label, out var passage))
                {
                    removed.Add(new RemovedCitation(label, "No passage with this label was returned in this turn."));
                    continue;
                }

                var key = $"{passage.DocumentId}:{passage.PageStart}:{passage.PageEnd}";
                if (!numberByKey.TryGetValue(key, out var number))
                {
                    number = sources.Count + 1;
                    numberByKey[key] = number;
                    sources.Add((number, passage, []));
                }

                var entry = sources[number - 1];
                if (!entry.ChunkIds.Contains(passage.ChunkId)) entry.ChunkIds.Add(passage.ChunkId);
                if (!numbers.Contains(number)) numbers.Add(number);
            }

            return numbers.Count == 0 ? string.Empty : string.Concat(numbers.Select(n => $"[{n}]"));
        });

        // Removing a citation can leave a space before punctuation ("value [S9]." -> "value .").
        result = SpaceBeforePunctuationRegex().Replace(result, "$1").Trim();

        var answerSources = sources
            .Select(s => new AnswerSource(s.Number, s.First.FileName, s.First.DocumentTitle, s.First.WebUrl, s.First.PageStart, s.First.PageEnd, s.First.Heading, s.ChunkIds))
            .ToList();

        return (result, answerSources, found.Distinct().ToList(), removed);
    }

    /// <summary>Sentences in an answer that carry no [n] citation. Recorded for troubleshooting; the answer is not changed for it.</summary>
    public static int CountUncitedSentences(string answer)
    {
        var count = 0;
        foreach (var line in answer.Split('\n'))
        {
            var trimmed = line.Trim().TrimStart('-', '*', '#', '>', ' ');
            if (trimmed.Length == 0) continue;
            foreach (var sentence in SentenceSplitRegex().Split(trimmed))
            {
                var s = sentence.Trim();
                // Short fragments ("Yes.", table separators, a closing question) aren't factual claims worth flagging.
                if (s.Length < 25 || s.EndsWith('?') || s.EndsWith(':')) continue;
                if (!NumberedCitationRegex().IsMatch(s)) count++;
            }
        }

        return count;
    }

    // [S1], [S1, S3], [s2; S4] — and the model sometimes writes [Source S1]. Labels are S + digits.
    [GeneratedRegex(@"\[(?:Sources?\s*)?(?<labels>S\d+(?:\s*[,;]\s*S\d+)*)\]", RegexOptions.IgnoreCase)]
    private static partial Regex CitationGroupRegex();

    [GeneratedRegex(@"[ \t]+([.,;:!?])")]
    private static partial Regex SpaceBeforePunctuationRegex();

    [GeneratedRegex(@"(?<=[.!?])\s+(?=[A-Z])")]
    private static partial Regex SentenceSplitRegex();

    [GeneratedRegex(@"\[\d+\]")]
    private static partial Regex NumberedCitationRegex();
}
