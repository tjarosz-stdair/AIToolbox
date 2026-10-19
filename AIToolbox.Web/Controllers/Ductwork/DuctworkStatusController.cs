using AIToolbox.Ductwork.Core.Status;
using AIToolbox.Web.Ductwork;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AIToolbox.Web.Controllers.Ductwork;

/// <summary>
/// The administrator's status page: whether the instance is ready, what is happening on it now, and how past jobs went. Read-only. Administrators
/// only, because it names every job's owner and who started each piece of work, and shows where the server keeps its files.
/// </summary>
[ApiController]
[Authorize(Policy = "AdminOnly")]
[AutoValidateAntiforgeryToken]
[DuctworkApiException]
[Route("ductwork/api/admin/status")]
public sealed class DuctworkStatusController(DuctworkStatusChecks checks, StatusRepository status) : ControllerBase
{
    /// <summary>Is it ready: schema, storage, workers, what is switched on, who can get in, anything stuck.</summary>
    [HttpGet("checks")]
    public async Task<IActionResult> Checks(CancellationToken ct) => DuctworkJson.Result(await checks.RunAsync(ct));

    /// <summary>What is happening now: work in flight, jobs still being worked on, who has what open. Cheap enough to ask every few seconds.</summary>
    [HttpGet("activity")]
    public async Task<IActionResult> Activity(CancellationToken ct) => DuctworkJson.Result(await status.GetActivityAsync(ct));

    /// <summary>How past jobs went: counts, time to complete, hours against the manual baseline, items, task reliability, owners.</summary>
    [HttpGet("stats")]
    public async Task<IActionResult> Stats([FromQuery] int? months, CancellationToken ct) => DuctworkJson.Result(await status.GetStatsAsync(months ?? 12, ct));
}
