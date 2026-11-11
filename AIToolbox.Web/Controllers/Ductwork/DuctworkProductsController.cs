using AIToolbox.Ductwork.Contracts;
using AIToolbox.Ductwork.Core.Counting;
using AIToolbox.Ductwork.Core.Jobs;
using AIToolbox.Web.Ductwork;
using Microsoft.AspNetCore.Mvc;

namespace AIToolbox.Web.Controllers.Ductwork;

/// <summary>
/// The products a job's items are bought as. The list belongs to the job: a person types a product in (later, looks it up from the ERP and the job keeps a copy),
/// and maps items to it. Changing the list or an item's product needs the edit lock; the list is readable by everyone on the job.
/// </summary>
[Route("ductwork/api/jobs/{jobId:long}")]
public sealed class DuctworkProductsController(JobRepository jobs, EditLockService locks, JobProductRepository products, EntityReviewRepository review) : DuctworkUserApiController
{
    [HttpGet("products")]
    public async Task<IActionResult> List(long jobId, CancellationToken ct)
    {
        await RequireMemberAsync(jobs, jobId, Email, ct);
        return Json(await products.ListByJobAsync(jobId, ct));
    }

    [HttpPost("products")]
    public async Task<IActionResult> Create(long jobId, [FromBody] CreateProductRequest request, CancellationToken ct)
    {
        var audit = Audit();
        var token = await locks.ResolveTokenAsync(jobId, FencingToken(), audit, ct);
        var unit = DuctworkParse.OptionalEnum<QuantityUnit>(request.PackUnit, "pack unit") ?? QuantityUnit.EA;
        var created = await products.CreateAsync(jobId, new NewJobProduct
        {
            // No pack size on an each product means it is bought one at a time.
            Name = request.Name ?? "", ItemCode = request.ItemCode, Description = request.Description, PackQuantity = request.PackQuantity ?? (unit == QuantityUnit.EA ? 1m : 0m),
            PackUnit = unit
        }, token, audit, ct);
        return Json(created, 201);
    }

    [HttpPatch("products/{productId:long}")]
    public async Task<IActionResult> Update(long jobId, long productId, [FromBody] UpdateProductRequest request, CancellationToken ct)
    {
        await RequireOwnedAsync(jobId, productId, ct);
        var audit = Audit();
        var token = await locks.ResolveTokenAsync(jobId, FencingToken(), audit, ct);
        var edit = new JobProductEdit
        {
            Name = request.Name, ItemCode = request.ItemCode, Description = request.Description, PackQuantity = request.PackQuantity,
            PackUnit = DuctworkParse.OptionalEnum<QuantityUnit>(request.PackUnit, "pack unit"), IsActive = request.IsActive
        };
        return Json(await products.UpdateAsync(productId, edit, request.ExpectedRevision, token, audit, ct));
    }

    /// <summary>Maps items to a product (or takes the product off them). Each item that changes gets a revision of its own, so it can be undone one by one.</summary>
    [HttpPost("products/assign")]
    public async Task<IActionResult> Assign(long jobId, [FromBody] AssignProductRequest request, CancellationToken ct)
    {
        var audit = Audit();
        await RequireMemberAsync(jobs, jobId, Email, ct);
        var wanted = request.EntityIds ?? [];
        var ids = await review.GetIdsAsync(jobId, wanted, ct);
        if (wanted.Distinct().Any(g => !ids.ContainsKey(g))) throw new KeyNotFoundException("One or more of those items are not on this job.");
        if (request.ProductId is { } productId) await RequireOwnedAsync(jobId, productId, ct);

        var token = await locks.ResolveTokenAsync(jobId, FencingToken(), audit, ct);
        var changed = await review.SetProductManyAsync(jobId, ids.Values.ToList(), request.ProductId, token, audit, ct);
        return Json(new { changed, requested = ids.Count });
    }

    /// <summary>The product must belong to the job in the URL, and the caller must be on that job.</summary>
    private async Task RequireOwnedAsync(long jobId, long productId, CancellationToken ct)
    {
        await RequireMemberAsync(jobs, jobId, Email, ct);
        var product = await products.GetAsync(productId, ct);
        if (product is null || product.JobId != jobId) throw new KeyNotFoundException($"Product {productId} does not exist on this job.");
    }
}
