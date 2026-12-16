using Azure;
using Azure.AI.DocumentIntelligence;

namespace AIToolbox.Web.Docs;

public sealed record LayoutExtraction(
    string Markdown,
    IReadOnlyList<PageSpan> Pages,
    IReadOnlyList<int> EmptyPages,
    int TableCount,
    string? Title,
    string ModelId,
    string? OperationId);

/// <summary>A Document Intelligence call failed; carries the HTTP status and the request id for Azure support.</summary>
public sealed class ExtractionException(string message, int? httpStatus, string? requestId, Exception? inner = null) : Exception(message, inner)
{
    public int? HttpStatus { get; } = httpStatus;
    public string? RequestId { get; } = requestId;
}

/// <summary>
/// Reads a PDF with Azure Document Intelligence's prebuilt-layout model, the same model P21 Toolbox's carrier document
/// extraction uses, asking for Markdown output: headings stay headings, tables come back as tables, and scanned pages are
/// read by OCR. Pages where no text at all was recovered are reported, because they usually mean a scan too poor to read.
/// </summary>
public sealed class LayoutExtractor
{
    public const string ModelId = "prebuilt-layout";

    public async Task<LayoutExtraction> ExtractAsync(DocumentIntelligenceSettings settings, byte[] pdf, CancellationToken ct)
    {
        var client = new DocumentIntelligenceClient(settings.Endpoint, new AzureKeyCredential(settings.Key));
        var options = new AnalyzeDocumentOptions(ModelId, BinaryData.FromBytes(pdf))
        {
            OutputContentFormat = DocumentContentFormat.Markdown
        };

        Operation<AnalyzeResult> operation;
        try
        {
            operation = await client.AnalyzeDocumentAsync(WaitUntil.Completed, options, ct);
        }
        catch (RequestFailedException ex)
        {
            var requestId = ex.GetRawResponse()?.Headers.TryGetValue("apim-request-id", out var id) == true ? id : null;
            throw new ExtractionException($"Document Intelligence failed ({ex.Status} {ex.ErrorCode}): {ex.Message}", ex.Status, requestId, ex);
        }

        var result = operation.Value;
        var pages = new List<PageSpan>();
        var empty = new List<int>();
        foreach (var page in result.Pages)
        {
            foreach (var span in page.Spans)
            {
                pages.Add(new PageSpan(page.PageNumber, span.Offset, span.Length));
            }

            if ((page.Words?.Count ?? 0) == 0 && (page.Lines?.Count ?? 0) == 0)
            {
                empty.Add(page.PageNumber);
            }
        }

        var title = result.Paragraphs?
            .FirstOrDefault(p => p.Role == ParagraphRole.Title)?.Content?.Trim();

        return new LayoutExtraction(
            result.Content ?? string.Empty,
            pages.OrderBy(p => p.Offset).ToList(),
            empty,
            result.Tables?.Count ?? 0,
            string.IsNullOrWhiteSpace(title) ? null : title,
            ModelId,
            operation.Id);
    }
}
