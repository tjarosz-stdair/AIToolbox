using System.Text;
using System.Text.RegularExpressions;

namespace AIToolbox.Web.Docs;

/// <summary>A span of the extracted Markdown that belongs to one PDF page.</summary>
public sealed record PageSpan(int PageNumber, int Offset, int Length);

/// <summary>One passage, before it is given an id and stored.</summary>
public sealed record ChunkDraft(int Ordinal, int PageStart, int PageEnd, string? Heading, string Content, int TokenEstimate, int TableCount);

public sealed record ChunkerSettings(int TargetTokens = 900, int MaxTokens = 1400, int MinTokens = 150, int OverlapMaxTokens = 120);

/// <summary>
/// Splits the Markdown that Document Intelligence's layout model produces into passages for the search index.
/// Passages follow the document's headings and stay near <see cref="ChunkerSettings.TargetTokens"/>. A table is kept
/// whole because spec values (I/O counts, power ratings) live in tables and are meaningless without their header row. Only a
/// table larger than <see cref="ChunkerSettings.MaxTokens"/> is split, by rows, with its header row repeated in every part.
/// Page header/footer/number comments are dropped: they repeat on every page and only add noise to search.
/// </summary>
public sealed partial class DocumentChunker
{
    private readonly ChunkerSettings _settings;

    public DocumentChunker(ChunkerSettings? settings = null)
    {
        _settings = settings ?? new ChunkerSettings();
    }

    /// <summary>About four characters per token: close enough for sizing passages, and the same for every provider.</summary>
    public static int EstimateTokens(string text) => (text.Length + 3) / 4;

    public IReadOnlyList<ChunkDraft> Chunk(string markdown, IReadOnlyList<PageSpan> pages)
    {
        var blocks = ParseBlocks(markdown);
        var chunks = new List<ChunkDraft>();
        var headingPath = new string?[6];

        var current = new List<Block>();
        var currentTokens = 0;
        string? currentHeading = null;

        // True while `current` holds only the paragraph carried over from the previous passage.
        var overlapOnly = false;

        void Add(Block block)
        {
            if (current.Count == 0) currentHeading = CurrentHeading(headingPath);
            current.Add(block);
            currentTokens += block.Tokens;
            overlapOnly = false;
        }

        void Clear()
        {
            current = [];
            currentTokens = 0;
            overlapOnly = false;
        }

        void Flush(bool carryOverlap)
        {
            // Nothing new since the last passage, or only a heading: a heading alone is not a passage, it waits for its text.
            if (current.Count == 0 || overlapOnly) { Clear(); return; }
            if (current.All(b => b.Kind == BlockKind.Heading)) return;

            var content = string.Join("\n\n", current.Select(b => b.Text)).Trim();
            var pageStart = PageOf(pages, current.Min(b => b.Start));
            var pageEnd = PageOf(pages, Math.Max(current.Max(b => b.End) - 1, 0));
            chunks.Add(new ChunkDraft(
                chunks.Count,
                pageStart,
                Math.Max(pageStart, pageEnd),
                currentHeading,
                content,
                EstimateTokens(content),
                current.Count(b => b.Kind == BlockKind.Table)));

            var last = current[^1];
            Clear();

            // A short closing paragraph is repeated at the start of the next passage, so a sentence that refers back to it still makes sense.
            if (carryOverlap && last.Kind == BlockKind.Paragraph && last.Tokens <= _settings.OverlapMaxTokens)
            {
                Add(last);
                overlapOnly = true;
            }
        }

        foreach (var block in blocks)
        {
            switch (block.Kind)
            {
                case BlockKind.Heading:
                    // The carried-over paragraph belongs to the previous section, not the new one.
                    if (overlapOnly) Clear();

                    // A new top-level section always starts a new passage; a sub-section does once the passage has some substance.
                    if (current.Any(b => b.Kind != BlockKind.Heading) && (block.Level <= 2 || currentTokens >= _settings.MinTokens))
                    {
                        Flush(carryOverlap: false);
                    }

                    headingPath[block.Level - 1] = block.HeadingText;
                    for (var i = block.Level; i < headingPath.Length; i++) headingPath[i] = null;
                    Add(block);
                    break;

                case BlockKind.Table:
                    if (block.Tokens > _settings.MaxTokens)
                    {
                        // Headings waiting in `current` go with the first part of the table.
                        if (current.Any(b => b.Kind != BlockKind.Heading)) Flush(carryOverlap: false);
                        foreach (var part in SplitTable(block))
                        {
                            Add(part);
                            Flush(carryOverlap: false);
                        }
                        break;
                    }

                    if (currentTokens + block.Tokens > _settings.MaxTokens && current.Any(b => b.Kind != BlockKind.Heading))
                    {
                        Flush(carryOverlap: false);
                    }

                    Add(block);
                    break;

                default:
                    foreach (var piece in block.Tokens > _settings.MaxTokens ? SplitParagraph(block) : [block])
                    {
                        if (currentTokens + piece.Tokens > _settings.TargetTokens && currentTokens >= _settings.MinTokens && !overlapOnly)
                        {
                            Flush(carryOverlap: true);
                        }

                        Add(piece);
                    }
                    break;
            }
        }

        Flush(carryOverlap: false);
        return chunks;
    }

    /// <summary>The page a character offset falls on. An offset between spans belongs to the page before it.</summary>
    public static int PageOf(IReadOnlyList<PageSpan> pages, int offset)
    {
        if (pages.Count == 0) return 1;
        var page = pages[0].PageNumber;
        foreach (var span in pages)
        {
            if (offset < span.Offset) break;
            page = span.PageNumber;
            if (offset < span.Offset + span.Length) break;
        }

        return page;
    }

    private static string? CurrentHeading(string?[] path)
    {
        var parts = path.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        return parts.Count == 0 ? null : string.Join(" > ", parts);
    }

    private enum BlockKind { Heading, Paragraph, Table, Figure }

    private sealed record Block(BlockKind Kind, string Text, int Start, int End, int Level = 0, string? HeadingText = null)
    {
        public int Tokens { get; } = EstimateTokens(Text);
    }

    private static List<Block> ParseBlocks(string markdown)
    {
        var blocks = new List<Block>();
        var text = markdown.Replace("\r\n", "\n");
        var lines = text.Split('\n');
        var offset = 0;

        var paragraph = new StringBuilder();
        var paragraphStart = -1;
        var paragraphEnd = 0;

        void EndParagraph()
        {
            if (paragraph.Length > 0)
            {
                var value = paragraph.ToString().Trim();
                if (value.Length > 0) blocks.Add(new Block(BlockKind.Paragraph, value, paragraphStart, paragraphEnd));
            }

            paragraph.Clear();
            paragraphStart = -1;
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var lineStart = offset;
            offset += line.Length + 1;
            var trimmed = line.Trim();

            if (trimmed.Length == 0)
            {
                EndParagraph();
                continue;
            }

            if (PageCommentRegex().IsMatch(trimmed))
            {
                EndParagraph();
                continue;
            }

            var heading = HeadingRegex().Match(trimmed);
            if (heading.Success)
            {
                EndParagraph();
                var headingText = CleanInline(heading.Groups[2].Value);
                if (headingText.Length > 0)
                {
                    blocks.Add(new Block(BlockKind.Heading, trimmed, lineStart, lineStart + line.Length, heading.Groups[1].Value.Length, headingText));
                }
                continue;
            }

            var opensTable = trimmed.StartsWith("<table", StringComparison.OrdinalIgnoreCase);
            var opensFigure = trimmed.StartsWith("<figure", StringComparison.OrdinalIgnoreCase);
            if (opensTable || opensFigure)
            {
                EndParagraph();
                var closing = opensTable ? "</table>" : "</figure>";
                var builder = new StringBuilder(line);
                var end = lineStart + line.Length;
                while (!builder.ToString().Contains(closing, StringComparison.OrdinalIgnoreCase) && i + 1 < lines.Length)
                {
                    i++;
                    builder.Append('\n').Append(lines[i]);
                    end = offset + lines[i].Length;
                    offset += lines[i].Length + 1;
                }

                var value = PageCommentRegex().Replace(builder.ToString(), string.Empty).Trim();
                if (value.Length > 0) blocks.Add(new Block(opensTable ? BlockKind.Table : BlockKind.Figure, value, lineStart, end));
                continue;
            }

            if (paragraphStart < 0) paragraphStart = lineStart;
            paragraphEnd = lineStart + line.Length;
            if (paragraph.Length > 0) paragraph.Append('\n');
            paragraph.Append(line.TrimEnd());
        }

        EndParagraph();
        return blocks;
    }

    private IEnumerable<Block> SplitTable(Block table)
    {
        var rows = TableRowRegex().Matches(table.Text).Select(m => m.Value).ToList();
        if (rows.Count < 2)
        {
            // Not a table we can split by rows; fall back to splitting its text.
            foreach (var piece in SplitParagraph(table with { Kind = BlockKind.Paragraph })) yield return piece with { Kind = BlockKind.Table };
            yield break;
        }

        var caption = CaptionRegex().Match(table.Text) is { Success: true } c ? c.Value : string.Empty;
        var header = rows[0];
        var budget = _settings.MaxTokens - EstimateTokens(header + caption) - 10;
        var part = new List<string>();
        var partTokens = 0;

        Block Build() => table with { Text = $"<table>{caption}\n{header}\n{string.Join("\n", part)}\n</table>" };

        foreach (var row in rows.Skip(1))
        {
            var rowTokens = EstimateTokens(row);
            if (part.Count > 0 && partTokens + rowTokens > budget)
            {
                yield return Build();
                part.Clear();
                partTokens = 0;
            }

            part.Add(row);
            partTokens += rowTokens;
        }

        if (part.Count > 0) yield return Build();
    }

    private IEnumerable<Block> SplitParagraph(Block block)
    {
        var sentences = SentenceRegex().Split(block.Text).Where(s => s.Length > 0).ToList();
        var builder = new StringBuilder();
        foreach (var sentence in sentences)
        {
            if (builder.Length > 0 && EstimateTokens(builder + sentence) > _settings.TargetTokens)
            {
                yield return block with { Text = builder.ToString().Trim() };
                builder.Clear();
            }

            // A single run-on "sentence" larger than the limit is cut at the limit.
            var remaining = sentence;
            while (EstimateTokens(remaining) > _settings.MaxTokens)
            {
                var cut = _settings.MaxTokens * 4;
                if (builder.Length > 0)
                {
                    yield return block with { Text = builder.ToString().Trim() };
                    builder.Clear();
                }
                yield return block with { Text = remaining[..cut].Trim() };
                remaining = remaining[cut..];
            }

            builder.Append(remaining).Append(' ');
        }

        if (builder.ToString().Trim().Length > 0) yield return block with { Text = builder.ToString().Trim() };
    }

    private static string CleanInline(string value) => value.Replace("**", string.Empty).Trim();

    [GeneratedRegex(@"<!--\s*(?:PageBreak|PageHeader|PageFooter|PageNumber)[^>]*-->", RegexOptions.IgnoreCase)]
    private static partial Regex PageCommentRegex();

    [GeneratedRegex(@"^(#{1,6})\s+(.+?)\s*#*$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"<tr\b.*?</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TableRowRegex();

    [GeneratedRegex(@"<caption\b.*?</caption>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CaptionRegex();

    [GeneratedRegex(@"(?<=[.!?])\s+")]
    private static partial Regex SentenceRegex();
}
