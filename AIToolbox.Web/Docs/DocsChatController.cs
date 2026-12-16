using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using AIToolbox.Web.Security;
using AIToolbox.Web.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc;

namespace AIToolbox.Web.Docs;

public sealed class DocsAskRequest
{
    [Required, StringLength(60)] public string KbKey { get; set; } = string.Empty;
    [Required, StringLength(4000, MinimumLength = 1)] public string Message { get; set; } = string.Empty;
    [StringLength(40)] public string? ClientVersion { get; set; }
}

public sealed class DocsKbRequest
{
    [Required, StringLength(60)] public string KbKey { get; set; } = string.Empty;
}

public sealed class DocsFeedbackRequest
{
    public Guid TurnId { get; set; }
    [Range(-1, 1)] public short Value { get; set; }
    [StringLength(2000)] public string? Comment { get; set; }
}

/// <summary>
/// Document Q&amp;A's chat API. The same actions answer on two routes:
/// <list type="bullet">
/// <item><c>/api/docs/...</c>: the Chrome extension's panel, with the extension's Entra bearer token (the app sends every /api request to JwtBearer).</item>
/// <item><c>/DocsChat/api/...</c>: the web page, with the sign-in cookie. Those requests must carry the <c>X-DocsChat</c> header, which a
/// cross-site form cannot send and a cross-site script cannot send without a CORS preflight this app refuses, so a cookie alone
/// cannot be used to ask questions or leave feedback on someone's behalf.</item>
/// </list>
/// Access is checked per knowledge base on every request (<see cref="DocsAccess"/>): a person sees and asks only the knowledge
/// bases granted to them in Admin &gt; Tools.
/// </summary>
[ApiController]
[Route("api/docs")]
[Route("DocsChat/api")]
public sealed class DocsChatController(
    DocsAccess access,
    DocsChatService chat,
    DocsTraceRepository traces,
    IMarkdownRenderer markdown,
    ILogger<DocsChatController> logger) : ControllerBase, IDisposable
{
    public const string CookieRequestHeader = "X-DocsChat";
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    [HttpGet("knowledge-bases")]
    public async Task<IActionResult> KnowledgeBases(CancellationToken ct)
    {
        if (RejectUnsafeCookieRequest() is { } rejected) return rejected;
        var (_, allowed) = await access.GetAllowedAsync(User, ct);
        return Ok(allowed.Select(k => new { kbKey = k.KbKey, displayName = k.DisplayName, description = k.Description }));
    }

    [HttpPost("ask")]
    public async Task Ask([FromBody] DocsAskRequest request, CancellationToken ct)
    {
        Response.ContentType = "application/x-ndjson";
        Response.Headers["Cache-Control"] = "no-cache";

        if (RejectUnsafeCookieRequest() is not null)
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            await WriteEventAsync(new { type = "error", message = "Request refused." }, ct);
            return;
        }

        var (email, kb) = await access.GetIfAllowedAsync(User, request.KbKey, ct);
        if (email is null || kb is null)
        {
            // Unknown, disabled and not-granted look the same, so the response does not reveal which knowledge bases exist.
            logger.LogWarning("Docs ask refused: {User} has no access to knowledge base {KbKey}.", User.GetEmailAddress(), request.KbKey);
            Response.StatusCode = StatusCodes.Status403Forbidden;
            await WriteEventAsync(new { type = "error", message = "You don't have access to that document library. Ask an administrator to grant it." }, ct);
            return;
        }

        await Response.StartAsync(ct);
        DocsTurnResult? result = null;
        try
        {
            await WriteEventAsync(new { type = "started" }, ct);

            result = await chat.AskAsync(
                new DocsTurnRequest(kb, email, request.Message.Trim(), IsBearer ? "extension" : "web", request.ClientVersion),
                (step, token) => WriteEventAsync(new { type = "toolStep", name = step.ToolName, description = step.Description }, token),
                ct);

            if (result.ResetMessage is not null)
            {
                await WriteEventAsync(new { type = "conversationReset", message = result.ResetMessage }, ct);
            }

            if (!result.Succeeded)
            {
                await WriteEventAsync(new { type = "error", turnId = result.TurnId, message = result.ErrorMessage }, ct);
                return;
            }

            await WriteEventAsync(new
            {
                type = "complete",
                turnId = result.TurnId,
                outcome = result.Outcome,
                messageHtml = markdown.Render(result.AnswerMarkdown).ToString(),
                sources = result.Sources.Select(s => new
                {
                    number = s.Number,
                    title = string.IsNullOrWhiteSpace(s.Title) ? s.FileName : s.Title,
                    fileName = s.FileName,
                    url = SafeUrl(s.WebUrl),
                    pageStart = s.PageStart,
                    pageEnd = s.PageEnd,
                    section = s.Heading
                })
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.LogInformation("Docs ask was abandoned by the client before the answer was ready.");
        }
        finally
        {
            // Saved after the answer has gone out, so a slow or failing trace write never delays or breaks the answer.
            if (result is not null) await chat.SaveTraceAsync(result.Trace);
        }
    }

    [HttpPost("feedback")]
    public async Task<IActionResult> Feedback([FromBody] DocsFeedbackRequest request, CancellationToken ct)
    {
        if (RejectUnsafeCookieRequest() is { } rejected) return rejected;
        var email = User.GetEmailAddress();
        if (string.IsNullOrWhiteSpace(email) || request.Value == 0) return BadRequest();
        var saved = await traces.SaveFeedbackAsync(request.TurnId, email, request.Value, request.Comment, ct);
        return saved ? Ok(new { success = true }) : NotFound();
    }

    [HttpPost("reset")]
    public async Task<IActionResult> Reset([FromBody] DocsKbRequest request, CancellationToken ct)
    {
        if (RejectUnsafeCookieRequest() is { } rejected) return rejected;
        var (email, kb) = await access.GetIfAllowedAsync(User, request.KbKey, ct);
        if (email is null || kb is null) return Forbid();
        await chat.ResetAsync(email, kb.KbKey, ct);
        return Ok(new { success = true });
    }

    [HttpPost("history")]
    public async Task<IActionResult> History([FromBody] DocsKbRequest request, CancellationToken ct)
    {
        if (RejectUnsafeCookieRequest() is { } rejected) return rejected;
        var (email, kb) = await access.GetIfAllowedAsync(User, request.KbKey, ct);
        if (email is null || kb is null) return Forbid();
        var turns = await chat.GetHistoryAsync(email, kb.KbKey, ct);
        return Ok(new
        {
            messages = turns.Select(t => new
            {
                role = t.Role,
                text = t.Text,
                html = t.Role == "assistant" ? markdown.Render(t.Text).ToString() : null
            })
        });
    }

    public void Dispose() => _writeLock.Dispose();

    private bool IsBearer => Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase);

    /// <summary>Cookie-authenticated calls must carry the custom header; bearer calls cannot be forged by a browser and need none.</summary>
    private IActionResult? RejectUnsafeCookieRequest()
    {
        if (IsBearer) return User.IsApiConsumer() ? Forbid(JwtBearerDefaults.AuthenticationScheme) : null;
        return Request.Headers.ContainsKey(CookieRequestHeader) ? null : StatusCode(StatusCodes.Status403Forbidden);
    }

    /// <summary>Only https links to the document are sent to the browser; anything else is dropped rather than rendered as a link.</summary>
    private static string? SafeUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;

    private async Task WriteEventAsync(object payload, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await Response.WriteAsync(JsonSerializer.Serialize(payload), ct);
            await Response.WriteAsync("\n", ct);
            await Response.Body.FlushAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
