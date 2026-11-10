using AIToolbox.Web.Controllers.Ductwork;
using static AIToolbox.Web.Tests.Ductwork.ApiHarness;

namespace AIToolbox.Web.Tests.Ductwork;

public class CountSettingsApiTests(DuctworkDatabase db) : IClassFixture<DuctworkDatabase>
{
    private readonly ApiHarness _h = new(db);

    [Fact]
    public async Task The_waste_settings_are_read_by_everyone_on_the_job_and_changed_only_with_the_edit_lock_within_their_limits()
    {
        var job = await _h.NewJobAsync();
        var (tab, token) = await _h.EditorLocksAsync(job);
        var api = () => _h.CountSettingsApi(Editor, tab, token);

        var start = await RunAsync(() => _h.CountSettingsApi(Viewer, NewTab()).Get(job, default));
        Assert.Equal((200, 0m, 15m), (start.Status, start["defaultWastePercent"].GetDecimal(), start["leftoverFlagPercent"].GetDecimal()));
        Assert.Equal(404, (await RunAsync(() => _h.CountSettingsApi(Stranger, NewTab()).Get(job, default))).Status);

        var set = await RunAsync(() => api().SetDefaults(job, new SetCountDefaultsRequest(7.5m, null), default));
        Assert.Equal((200, 7.5m, 15m), (set.Status, set["defaultWastePercent"].GetDecimal(), set["leftoverFlagPercent"].GetDecimal()));
        var line = await RunAsync(() => api().SetLine(job, new SetLineWasteRequest("|||flex duct|7in||||lf|1", 12m), default));
        Assert.Equal(12m, line["lines"].GetProperty("|||flex duct|7in||||lf|1").GetDecimal());
        var cleared = await RunAsync(() => api().SetLine(job, new SetLineWasteRequest("|||flex duct|7in||||lf|1", null), default));
        Assert.Equal(0, cleared["lines"].EnumerateObject().Count());

        Assert.Equal(422, (await RunAsync(() => api().SetDefaults(job, new SetCountDefaultsRequest(500m, null), default))).Status);
        Assert.Equal(422, (await RunAsync(() => api().SetLine(job, new SetLineWasteRequest("", 5m), default))).Status);
        var viewer = await RunAsync(() => _h.CountSettingsApi(Viewer, NewTab(), token).SetDefaults(job, new SetCountDefaultsRequest(5m, null), default));
        Assert.True(viewer.Status is 403 or 409);
    }
}
