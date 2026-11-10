using AIToolbox.Ductwork.Core.Counting;
using AIToolbox.Ductwork.Core.Jobs;
using AIToolbox.Web.Ductwork;
using Microsoft.AspNetCore.Mvc;

namespace AIToolbox.Web.Controllers.Ductwork;

/// <summary>
/// The run layers of a job: named colour groups for traced duct runs. A new run is put on the layer named after its type and size, and a person can move it to any
/// other layer or recolour a layer. Layers only change how runs are drawn, never what is counted. Changing them needs the edit lock; the list is readable by everyone on the job.
/// </summary>
[Route("ductwork/api/jobs/{jobId:long}")]
public sealed class DuctworkRunLayersController(JobRepository jobs, EditLockService locks, RunLayerRepository layers) : DuctworkUserApiController
{
    [HttpGet("run-layers")]
    public async Task<IActionResult> List(long jobId, CancellationToken ct)
    {
        await RequireMemberAsync(jobs, jobId, Email, ct);
        return Json(await layers.ListByJobAsync(jobId, ct));
    }

    [HttpPost("run-layers")]
    public async Task<IActionResult> Create(long jobId, [FromBody] CreateRunLayerRequest request, CancellationToken ct)
    {
        var audit = Audit();
        var token = await locks.ResolveTokenAsync(jobId, FencingToken(), audit, ct);
        return Json(await layers.CreateAsync(jobId, request.Name ?? "", request.Color, token, audit, ct), 201);
    }

    [HttpPatch("run-layers/{runLayerId:long}")]
    public async Task<IActionResult> Update(long jobId, long runLayerId, [FromBody] UpdateRunLayerRequest request, CancellationToken ct)
    {
        await RequireOwnedAsync(jobId, runLayerId, ct);
        var audit = Audit();
        var token = await locks.ResolveTokenAsync(jobId, FencingToken(), audit, ct);
        return Json(await layers.UpdateAsync(runLayerId, new RunLayerEdit { Name = request.Name, Color = request.Color }, request.ExpectedRevision, token, audit, ct));
    }

    [HttpDelete("run-layers/{runLayerId:long}")]
    public async Task<IActionResult> Delete(long jobId, long runLayerId, CancellationToken ct)
    {
        await RequireOwnedAsync(jobId, runLayerId, ct);
        var audit = Audit();
        var token = await locks.ResolveTokenAsync(jobId, FencingToken(), audit, ct);
        return Json(new { removed = await layers.DeleteAsync(runLayerId, token, audit, ct) });
    }

    /// <summary>The layer must belong to the job in the URL, and the caller must be on that job.</summary>
    private async Task RequireOwnedAsync(long jobId, long runLayerId, CancellationToken ct)
    {
        await RequireMemberAsync(jobs, jobId, Email, ct);
        var layer = await layers.GetAsync(runLayerId, ct);
        if (layer is null || layer.JobId != jobId) throw new KeyNotFoundException($"Layer {runLayerId} does not exist on this job.");
    }
}
