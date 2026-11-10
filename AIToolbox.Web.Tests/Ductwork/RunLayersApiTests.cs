using AIToolbox.Web.Controllers.Ductwork;
using static AIToolbox.Web.Tests.Ductwork.ApiHarness;

namespace AIToolbox.Web.Tests.Ductwork;

public class RunLayersApiTests(DuctworkDatabase db) : IClassFixture<DuctworkDatabase>
{
    private readonly ApiHarness _h = new(db);

    [Fact]
    public async Task A_layer_is_made_listed_recoloured_and_removed_through_the_api_with_the_edit_rules()
    {
        var job = await _h.NewJobAsync();
        var (tab, token) = await _h.EditorLocksAsync(job);
        var api = () => _h.RunLayersApi(Editor, tab, token);

        var made = await RunAsync(() => api().Create(job, new CreateRunLayerRequest("Flex duct 4in", null), default));
        Assert.Equal((201, "Flex duct 4in", 1), (made.Status, made["name"].GetString(), made["revision"].GetInt32()));
        Assert.Matches("^#[0-9a-f]{6}$", made["color"].GetString()!);
        var id = made["runLayerId"].GetInt64();

        Assert.Equal(422, (await RunAsync(() => api().Create(job, new CreateRunLayerRequest(" flex DUCT 4in ", null), default))).Status);   // the name is taken
        Assert.Equal(422, (await RunAsync(() => api().Create(job, new CreateRunLayerRequest("Odd", "blue"), default))).Status);              // not #rrggbb

        // Everyone on the job reads the list; a stranger cannot tell the job exists.
        Assert.Equal(1, (await RunAsync(() => _h.RunLayersApi(Viewer, NewTab()).List(job, default))).Body.GetArrayLength());
        Assert.Equal(404, (await RunAsync(() => _h.RunLayersApi(Stranger, NewTab()).List(job, default))).Status);
        // Only someone holding the edit lock can change it.
        Assert.True((await RunAsync(() => _h.RunLayersApi(Viewer, NewTab(), token).Create(job, new CreateRunLayerRequest("Viewer's", null), default))).Status is 403 or 409);

        var edited = await RunAsync(() => api().Update(job, id, new UpdateRunLayerRequest(1, null, "#DC2626"), default));
        Assert.Equal((200, 2, "#dc2626"), (edited.Status, edited["revision"].GetInt32(), edited["color"].GetString()));
        Assert.Equal(409, (await RunAsync(() => api().Update(job, id, new UpdateRunLayerRequest(1, "stale", null), default))).Status);

        // A layer of another job does not exist here.
        var other = await _h.NewJobAsync();
        var (otherTab, otherToken) = await _h.EditorLocksAsync(other);
        Assert.Equal(404, (await RunAsync(() => _h.RunLayersApi(Editor, otherTab, otherToken).Update(other, id, new UpdateRunLayerRequest(2, "x", null), default))).Status);
        Assert.Equal(404, (await RunAsync(() => _h.RunLayersApi(Editor, otherTab, otherToken).Delete(other, id, default))).Status);

        Assert.True((await RunAsync(() => api().Delete(job, id, default)))["removed"].GetBoolean());
        Assert.Equal(404, (await RunAsync(() => api().Delete(job, id, default))).Status);
    }
}
