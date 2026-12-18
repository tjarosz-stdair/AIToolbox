using AIToolbox.Web.SchemaAdmin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AIToolbox.Web.Controllers;

[Authorize(Policy = "AdminOnly")]
[Route("Admin")]
public sealed class AdminController(SchemaStatusService schemaStatus) : Controller
{
    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        // A badge on the Database Updates tile so pending changes are noticed. Never allowed to break the dashboard.
        try
        {
            var all = await schemaStatus.GetAllAsync(cancellationToken);
            ViewData["PendingSchemaChanges"] = all.Where(s => s.Definition.ApplyAllowed).Sum(s => s.PendingCount);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        return View();
    }
}
