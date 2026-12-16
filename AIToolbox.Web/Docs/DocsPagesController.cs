using AIToolbox.Web.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AIToolbox.Web.Docs;

public sealed record DocsChatPageModel(string Mode, string ApiBase, string? ParentOrigin, string? InitialKbKey);

/// <summary>The Document Q&amp;A chat page on the web site (cookie sign-in).</summary>
[Route("DocsChat")]
public sealed class DocsChatPageController : Controller
{
    [HttpGet("")]
    public IActionResult Index([FromQuery] string? kb) =>
        View("~/Views/DocsChat/Index.cshtml", new DocsChatPageModel("cookie", Url.Content("~/DocsChat/api"), null, kb));
}

/// <summary>
/// The same chat as a panel the AI Toolbox Chrome extension frames in its side panel. The page itself holds no data and so allows
/// anonymous loading; every question goes to /api/docs with the extension's Entra bearer token, which the panel receives from its
/// parent by postMessage and only from the configured parent origin (Embed:ParentOrigins, the extension's origin). Framing is
/// limited to that origin by frame-ancestors, as for the existing /embed/chat panel.
/// </summary>
[AllowAnonymous]
[Route("embed/docs-chat")]
public sealed class DocsEmbedController(IEmbedOriginResolver originResolver) : Controller
{
    [HttpGet("")]
    public IActionResult Index([FromQuery] string? parentOrigin, [FromQuery] string? kb)
    {
        var resolved = originResolver.Resolve(parentOrigin);
        if (resolved is null)
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            Response.Headers["Content-Security-Policy"] = "frame-ancestors 'none'";
            Response.Headers["Cache-Control"] = "no-store";
            return Content("This panel can only be opened from the AI Toolbox extension.", "text/plain");
        }

        Response.Headers["Content-Security-Policy"] =
            "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self' data:; " +
            $"frame-ancestors {resolved}; base-uri 'none'; form-action 'none'; object-src 'none'";
        Response.Headers["Cache-Control"] = "no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        return View("~/Views/DocsChat/Embed.cshtml", new DocsChatPageModel("bearer", Url.Content("~/api/docs"), resolved, kb));
    }
}
