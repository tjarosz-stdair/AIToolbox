using AIToolbox.Ductwork.Core.Counting;
using AIToolbox.Ductwork.Core.Jobs;
using AIToolbox.Web.Ductwork;
using Microsoft.AspNetCore.Mvc;

namespace AIToolbox.Web.Controllers.Ductwork;

/// <summary>
/// A person's settings on the count sheet: the job's default waste allowance, how much leftover in a run's last pack earns a warning, and the allowance for one line of the
/// totals. They sit beside a count that is computed and never change it. Reading is open to everyone on the job; changing needs the edit lock.
/// </summary>
[Route("ductwork/api/jobs/{jobId:long}/count-settings")]
public sealed class DuctworkCountSettingsController(JobRepository jobs, EditLockService locks, CountSettingsRepository settings) : DuctworkUserApiController
{
    [HttpGet]
    public async Task<IActionResult> Get(long jobId, CancellationToken ct)
    {
        await RequireMemberAsync(jobs, jobId, Email, ct);
        return Json(Shape(await settings.GetAsync(jobId, ct)));
    }

    [HttpPut]
    public async Task<IActionResult> SetDefaults(long jobId, [FromBody] SetCountDefaultsRequest request, CancellationToken ct)
    {
        var audit = Audit();
        var token = await locks.ResolveTokenAsync(jobId, FencingToken(), audit, ct);
        return Json(Shape(await settings.SetDefaultsAsync(jobId, request.DefaultWastePercent, request.LeftoverFlagPercent, token, audit, ct)));
    }

    /// <summary>Sets the allowance of one line of the totals (named by the key the count sheet gave it), or with no percentage takes it off so the default applies.</summary>
    [HttpPut("lines")]
    public async Task<IActionResult> SetLine(long jobId, [FromBody] SetLineWasteRequest request, CancellationToken ct)
    {
        var audit = Audit();
        var token = await locks.ResolveTokenAsync(jobId, FencingToken(), audit, ct);
        return Json(Shape(await settings.SetLineWasteAsync(jobId, request.LineKey ?? "", request.WastePercent, token, audit, ct)));
    }

    private static object Shape(CountSettings s) => new { defaultWastePercent = s.DefaultWastePercent, leftoverFlagPercent = s.LeftoverFlagPercent, lines = s.LineWastePercent };
}
