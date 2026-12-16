using System.Text;
using AIToolbox.Ductwork.Core.Data;
using AIToolbox.Web.Docs;

namespace AIToolbox.Web.Tests.Docs;

public class ModelNumberExtractorTests
{
    [Fact]
    public void Extract_FindsHyphenatedModelNumber_InBothForms()
    {
        var found = new ModelNumberExtractor().Extract("The TV-UCXP683T controller has 6 universal inputs.");

        Assert.Contains("TV-UCXP683T", found);
        Assert.Contains("TVUCXP683T", found);
    }

    [Theory]
    [InlineData("Power: 24VAC, 50HZ, 100MA, 4-20MA loop")]
    [InlineData("See section V9 and REV3 on page 12")]
    [InlineData("i-Vu Pro 9.0 runs on Windows")]
    [InlineData("Supports BACnet MS/TP at 76.8 kbps")]
    [InlineData("the 1st, 2nd and 3rd outputs")]
    public void Extract_IgnoresUnitsVersionsAndWords(string text)
    {
        Assert.Empty(new ModelNumberExtractor().Extract(text));
    }

    [Fact]
    public void Extract_UsesExtraPattern()
    {
        var found = new ModelNumberExtractor(@"\bZZ\d{3}\b").Extract("Use part zz123 here.");

        Assert.Contains("ZZ123", found);
    }

    [Fact]
    public void SearchForms_ReturnsWrittenAndCompact()
    {
        Assert.Equal(["TV-UCXP683T", "TVUCXP683T"], ModelNumberExtractor.SearchForms(" tv-ucxp683t "));
        Assert.Equal(["OPNPSM"], ModelNumberExtractor.SearchForms("OPNPSM"));
    }
}

public class DocumentChunkerTests
{
    private static string Table(int rows)
    {
        var sb = new StringBuilder("<table>\n<tr><th>Point</th><th>Type</th></tr>\n");
        for (var i = 1; i <= rows; i++) sb.Append($"<tr><td>Input {i} with a fairly long description of the point</td><td>Universal 0-10 V</td></tr>\n");
        return sb.Append("</table>").ToString();
    }

    [Fact]
    public void Chunk_KeepsTableWhole_AndRecordsHeadingAndPages()
    {
        var page1 = "# TV-UCXP683T Data Sheet\n\nThe controller is a programmable device.\n\n<!-- PageFooter=\"Page 1\" -->\n";
        var page2 = "## Inputs and outputs\n\n" + Table(10) + "\n";
        var markdown = page1 + page2;
        PageSpan[] pages = [new(1, 0, page1.Length), new(2, page1.Length, page2.Length)];

        var chunks = new DocumentChunker().Chunk(markdown, pages);

        var tableChunk = Assert.Single(chunks, c => c.TableCount > 0);
        Assert.Contains("<tr><th>Point</th>", tableChunk.Content);
        Assert.Contains("Input 10", tableChunk.Content);
        Assert.Equal(2, tableChunk.PageEnd);
        Assert.Contains("Inputs and outputs", tableChunk.Heading);
        Assert.DoesNotContain(chunks, c => c.Content.Contains("PageFooter"));
    }

    [Fact]
    public void Chunk_SplitsOversizedTableByRows_RepeatingHeader()
    {
        var markdown = "# Points\n\n" + Table(200);
        var chunks = new DocumentChunker(new ChunkerSettings(TargetTokens: 300, MaxTokens: 400, MinTokens: 50)).Chunk(markdown, [new(1, 0, markdown.Length)]);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c => Assert.Contains("<tr><th>Point</th><th>Type</th></tr>", c.Content));
        Assert.All(chunks, c => Assert.True(c.TokenEstimate <= 400 + 20, $"chunk of {c.TokenEstimate} tokens"));
        var allText = string.Join("\n", chunks.Select(c => c.Content));
        for (var i = 1; i <= 200; i++) Assert.Contains($"Input {i} with", allText);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(99, 1)]
    [InlineData(100, 2)]
    [InlineData(250, 3)]
    [InlineData(10_000, 3)]
    public void PageOf_MapsOffsets(int offset, int expected)
    {
        PageSpan[] pages = [new(1, 0, 100), new(2, 100, 100), new(3, 200, 100)];
        Assert.Equal(expected, DocumentChunker.PageOf(pages, offset));
    }
}

public class GroundingValidatorTests
{
    private static readonly IssuedPassage[] Issued =
    [
        new("S1", "controls-1-0001", 1, "a.pdf", "Doc A", "https://x/a.pdf", 3, 3, "Inputs"),
        new("S2", "controls-1-0002", 1, "a.pdf", "Doc A", "https://x/a.pdf", 3, 3, "Inputs"),
        new("S3", "controls-2-0001", 2, "b.pdf", "Doc B", "https://x/b.pdf", 7, 8, "Power")
    ];

    [Fact]
    public void Answer_WithValidCitations_IsRenumberedAndSourced()
    {
        var result = GroundingValidator.Validate("It has 6 inputs [S2]. It needs 24 VAC [S3]. Same page [S1].", Issued);

        Assert.Equal(AnswerClassification.Answered, result.Classification);
        Assert.Equal("It has 6 inputs [1]. It needs 24 VAC [2]. Same page [1].", result.AnswerMarkdown);
        Assert.Equal(2, result.Sources.Count);
        Assert.Equal(["controls-1-0002", "controls-1-0001"], result.Sources[0].ChunkIds);
        Assert.Equal("https://x/b.pdf", result.Sources[1].WebUrl);
    }

    [Fact]
    public void Answer_WithNoCitations_IsReplacedWithNotFound()
    {
        var result = GroundingValidator.Validate("It has 6 inputs.", Issued);

        Assert.Equal(AnswerClassification.ValidatorReplaced, result.Classification);
        Assert.Equal(GroundingValidator.NotFoundMessage, result.AnswerMarkdown);
        Assert.Empty(result.Sources);
    }

    [Fact]
    public void Answer_CitingOnlyUnknownPassages_IsReplaced_AndRemovalsRecorded()
    {
        var result = GroundingValidator.Validate("It has 6 inputs [S9] [3].", Issued);

        Assert.Equal(AnswerClassification.ValidatorReplaced, result.Classification);
        Assert.Contains(result.CitationsRemoved, r => r.Label == "S9");
        Assert.Contains(result.CitationsRemoved, r => r.Label == "[3]");
    }

    [Fact]
    public void InvalidCitation_IsDropped_WhenAnotherIsValid()
    {
        var result = GroundingValidator.Validate("It has 6 inputs [S1, S9].", Issued);

        Assert.Equal(AnswerClassification.Answered, result.Classification);
        Assert.Equal("It has 6 inputs [1].", result.AnswerMarkdown);
        Assert.Single(result.CitationsRemoved);
    }

    [Fact]
    public void NotFoundTag_ShowsOnlyTheStandardMessage()
    {
        var result = GroundingValidator.Validate("**[[NOT_FOUND]]** but probably 8 inputs", Issued);

        Assert.Equal(AnswerClassification.NotFound, result.Classification);
        Assert.Equal(GroundingValidator.NotFoundMessage, result.AnswerMarkdown);
    }

    [Fact]
    public void ClarifyTag_NeedsNoCitation()
    {
        var result = GroundingValidator.Validate("[[CLARIFY]] Which controller do you mean?", Issued);

        Assert.Equal(AnswerClassification.Clarifying, result.Classification);
        Assert.Equal("Which controller do you mean?", result.AnswerMarkdown);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void EmptyAnswer_IsReplaced(string? raw)
    {
        Assert.Equal(AnswerClassification.ValidatorReplaced, GroundingValidator.Validate(raw, Issued).Classification);
    }
}

public class DocsIngestPathTests
{
    private static readonly Dictionary<string, DocsIngestService.FolderNode> Folders = new()
    {
        ["root"] = new("library", "Controls Manuals"),
        ["f1"] = new("root", "Data Sheets"),
        ["f2"] = new("f1", "Controllers"),
        ["other"] = new("library", "Elsewhere")
    };

    [Fact]
    public void TryGetPath_BuildsPathUnderRoot()
    {
        Assert.True(DocsIngestService.TryGetPath("f2", "root", "Controls Manuals", Folders, out var path));
        Assert.Equal("Controls Manuals/Data Sheets/Controllers", path);

        Assert.True(DocsIngestService.TryGetPath("root", "root", "/Controls Manuals/", Folders, out path));
        Assert.Equal("Controls Manuals", path);
    }

    [Fact]
    public void TryGetPath_RejectsFoldersOutsideRoot_OrUnknown()
    {
        Assert.False(DocsIngestService.TryGetPath("other", "root", "Controls Manuals", Folders, out _));
        Assert.False(DocsIngestService.TryGetPath("missing", "root", "Controls Manuals", Folders, out _));
        Assert.False(DocsIngestService.TryGetPath(null, "root", "Controls Manuals", Folders, out _));
    }

    [Fact]
    public void TryGetPath_StopsOnCycles()
    {
        var cyclic = new Dictionary<string, DocsIngestService.FolderNode> { ["a"] = new("b", "A"), ["b"] = new("a", "B") };
        Assert.False(DocsIngestService.TryGetPath("a", "root", "", cyclic, out _));
    }
}

public class DocsSearchFilterTests
{
    [Fact]
    public void BuildFilter_AlwaysScopesToKnowledgeBase()
    {
        Assert.Equal("kbKey eq 'controls'", DocsSearchIndex.BuildFilter("controls", null));
    }

    [Fact]
    public void BuildFilter_EscapesQuotes_AndAddsModelNumbers()
    {
        var filter = DocsSearchIndex.BuildFilter("o'brien", ["TV-UCXP683T", "TVUCXP683T", "A|B'C"]);

        Assert.Equal("kbKey eq 'o''brien' and modelNumbers/any(m: search.in(m, 'TV-UCXP683T|TVUCXP683T|AB''C', '|'))", filter);
    }
}

public class DocsMigrationTests
{
    [Fact]
    public void DocsMigrations_AreEmbeddedAndOrdered()
    {
        var runner = DocsMigrationService.CreateRunner();

        Assert.NotEmpty(runner.Migrations);
        Assert.Equal(1, runner.Migrations[0].Version);
        Assert.Contains("CREATE TABLE docs.QueryTurns", runner.Migrations[0].Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(runner.Migrations.Select(m => m.Version).OrderBy(v => v), runner.Migrations.Select(m => m.Version));
    }

    [Fact]
    public void DuctworkRunner_DoesNotPickUpDocsScripts()
    {
        Assert.DoesNotContain(new MigrationRunner().Migrations, m => m.Sql.Contains("docs.KnowledgeBases", StringComparison.OrdinalIgnoreCase));
    }
}
