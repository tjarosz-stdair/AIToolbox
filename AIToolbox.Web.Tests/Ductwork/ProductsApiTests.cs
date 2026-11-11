using AIToolbox.Web.Controllers.Ductwork;
using static AIToolbox.Web.Tests.Ductwork.ApiHarness;

namespace AIToolbox.Web.Tests.Ductwork;

public class ProductsApiTests(DuctworkDatabase db) : IClassFixture<DuctworkDatabase>
{
    private readonly ApiHarness _h = new(db);

    [Fact]
    public async Task A_product_is_added_listed_edited_and_mapped_to_items_through_the_api_with_the_edit_rules()
    {
        var job = await _h.NewJobAsync();
        var (tab, token) = await _h.EditorLocksAsync(job);
        var api = () => _h.ProductsApi(Editor, tab, token);

        var made = await RunAsync(() => api().Create(job, new CreateProductRequest("7in flex 25 ft bag", "FD7-25", "Flexible duct", 25, "LF"), default));
        Assert.Equal((201, "7in flex 25 ft bag", 25m, "LF", "Manual", true), (made.Status, made["name"].GetString(), made["packQuantity"].GetDecimal(), made["packUnit"].GetString(), made["source"].GetString(), made["isActive"].GetBoolean()));
        var productId = made["productId"].GetInt64();

        Assert.Equal(422, (await RunAsync(() => api().Create(job, new CreateProductRequest("7in flex 25 ft bag", null, null, 25, "LF"), default))).Status);      // the name is taken
        Assert.Equal(422, (await RunAsync(() => api().Create(job, new CreateProductRequest("Nothing", null, null, 0, "LF"), default))).Status);                  // an empty pack
        Assert.Equal(400, (await RunAsync(() => api().Create(job, new CreateProductRequest("Odd", null, null, 5, "yards"), default))).Status);                   // not a unit

        // No pack size: an each product is bought one at a time (stored as 1 EA); a length or area product still needs one.
        var each = await RunAsync(() => api().Create(job, new CreateProductRequest("12x6 sidewall register", null, null, null, "EA"), default));
        Assert.Equal((201, 1m, "EA"), (each.Status, each["packQuantity"].GetDecimal(), each["packUnit"].GetString()));
        Assert.Equal(422, (await RunAsync(() => api().Create(job, new CreateProductRequest("Bare duct", null, null, null, "LF"), default))).Status);

        // Everyone on the job can read the list; someone who is not on it cannot see it exists.
        var list = await RunAsync(() => _h.ProductsApi(Viewer, NewTab()).List(job, default));
        Assert.Equal(2, list.Body.GetArrayLength());
        Assert.Equal(404, (await RunAsync(() => _h.ProductsApi(Stranger, NewTab()).List(job, default))).Status);

        // Only someone holding the edit lock can change it.
        var viewer = await RunAsync(() => _h.ProductsApi(Viewer, NewTab(), token).Create(job, new CreateProductRequest("Viewer's", null, null, 5, "EA"), default));
        Assert.True(viewer.Status is 403 or 409);

        var edited = await RunAsync(() => api().Update(job, productId, new UpdateProductRequest(1, "7in flex, 50 ft box", null, null, 50, null, null), default));
        Assert.Equal((200, 2, 50m), (edited.Status, edited["revision"].GetInt32(), edited["packQuantity"].GetDecimal()));
        Assert.Equal(409, (await RunAsync(() => api().Update(job, productId, new UpdateProductRequest(1, "stale", null, null, null, null, null), default))).Status);

        // A product of another job does not exist here.
        var other = await _h.NewJobAsync();
        var (otherTab, otherToken) = await _h.EditorLocksAsync(other);
        Assert.Equal(404, (await RunAsync(() => _h.ProductsApi(Editor, otherTab, otherToken).Update(other, productId, new UpdateProductRequest(1, "hijack", null, null, null, null, null), default))).Status);

        // Items are mapped through the review API (one item) and the assign endpoint (many); a unit that does not fit is refused.
        var review = () => _h.ReviewApi(Editor, tab, token);
        var run = await RunAsync(() => review().Add(job, new AddEntityRequest("Flex duct", null, null, "7in", null, null, null, 10, "LF", null, null, null, null, null, null, null, productId), default));
        Assert.Equal((201, productId), (run.Status, run["jobProductId"].GetInt64()));
        var boot = await RunAsync(() => review().Add(job, new AddEntityRequest("Boot", null, null, null, null, null, null, 1, "EA", null, null, null, null, null, null), default));
        var mismatch = await RunAsync(() => review().Add(job, new AddEntityRequest("Boot", null, null, null, null, null, null, 1, "EA", null, null, null, null, null, null, null, productId), default));
        Assert.Equal(422, mismatch.Status);

        var bootId = boot["publicId"].GetGuid();
        var assigned = await RunAsync(() => api().Assign(job, new AssignProductRequest([run["publicId"].GetGuid(), bootId], productId), default));
        Assert.Equal(422, assigned.Status);                                                                                                                         // the boot cannot be bought by the foot
        var cleared = await RunAsync(() => api().Assign(job, new AssignProductRequest([run["publicId"].GetGuid()], null), default));
        Assert.Equal((200, 1), (cleared.Status, cleared["changed"].GetInt32()));
        Assert.Equal(404, (await RunAsync(() => api().Assign(job, new AssignProductRequest([Guid.NewGuid()], productId), default))).Status);                      // an item that is not on this job
    }
}
