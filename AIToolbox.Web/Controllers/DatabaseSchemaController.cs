using AIToolbox.Web.Security;
using AIToolbox.Web.SchemaAdmin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AIToolbox.Web.Controllers;

/// <summary>
/// One place to see every feature's database changes: what is pending, what each does and why it is needed, and a button to
/// apply them, so schema changes are a deliberate click and never a side effect of deploying or editing a setting.
/// </summary>
[Authorize(Policy = "AdminOnly")]
[Route("Admin/Database")]
public sealed class DatabaseSchemaController(SchemaStatusService status) : Controller
{
    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct) => View(await status.GetAllAsync(ct));

    [HttpPost("Apply")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Apply(string schema, CancellationToken ct)
    {
        var definition = SchemaCatalog.Find(schema ?? "");
        if (definition is null) return NotFound();

        var result = await status.ApplyAsync(definition, User.GetEmailAddress(), ct);
        TempData[result.Success ? "StatusMessage" : "ErrorMessage"] = result.Message;
        return RedirectToAction(nameof(Index));
    }
}
