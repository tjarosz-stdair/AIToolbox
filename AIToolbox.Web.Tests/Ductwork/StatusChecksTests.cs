using System.Reflection;
using AIToolbox.Ductwork.Contracts;
using AIToolbox.Ductwork.Core.Jobs;
using AIToolbox.Ductwork.Core.Status;
using AIToolbox.Ductwork.Core.Tasks;
using AIToolbox.Web.Controllers.Ductwork;
using AIToolbox.Web.Data;
using AIToolbox.Web.Ductwork;
using AIToolbox.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using static AIToolbox.Web.Tests.Ductwork.ApiHarness;

namespace AIToolbox.Web.Tests.Ductwork;

/// <summary>The administrator's readiness checks: each tells a person bringing the site up what is wrong and what to do, and none says "fine" about something it could not check.</summary>
public sealed class StatusChecksTests(DuctworkDatabase db) : IClassFixture<DuctworkDatabase>, IDisposable
{
    private readonly ApiHarness _h = new(db);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ductwork-status-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    /// <summary>The platform repository has dozens of members and the checks use one, so every other member answers with an empty result.</summary>
    private class PlatformStub : DispatchProxy
    {
        public ToolDefinition? Tool { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var returns = method!.ReturnType;
            if (method.Name == nameof(IPlatformRepository.GetToolAsync)) return Task.FromResult(Tool);
            if (returns == typeof(Task)) return Task.CompletedTask;
            if (returns.IsGenericType && returns.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var inner = returns.GetGenericArguments()[0];
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, [inner.IsValueType ? Activator.CreateInstance(inner) : null]);
            }

            return null;
        }
    }

    private sealed class FakeEnvironment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static ToolDefinition Tool(bool enabled = true, ToolAccessMode mode = ToolAccessMode.RequiresApproval) =>
        new() { ToolKey = DuctworkTool.ToolKey, DisplayName = "Ductwork Takeoff", IsEnabled = enabled, AccessMode = mode };

    private DuctworkStatusChecks Checks(DuctworkOptions? options = null, ToolDefinition? tool = null, StatusRepository? status = null)
    {
        var platform = DispatchProxy.Create<IPlatformRepository, PlatformStub>();
        ((PlatformStub)(object)platform).Tool = tool;
        var opts = options ?? new DuctworkOptions { ArtifactRoot = Path.Combine(_root, "drawings"), ArchiveRoot = Path.Combine(_root, "archive") };
        return new DuctworkStatusChecks(status ?? _h.StatusRepo, _h.Registry, _h.BindingRepo, _h.Permissions, _h.VisionRepo, platform, Options.Create(opts), new FakeEnvironment(_root));
    }

    private static StatusCheck Find(StatusChecksReport report, string id) => report.Checks.Single(c => c.Id == id);

    [Fact]
    public async Task A_fresh_site_is_not_ready_and_says_why_and_what_to_do()
    {
        var report = await Checks(tool: Tool()).RunAsync();

        Assert.Equal(CheckLevel.Ok, Find(report, "schema").Level);                             // the test database has every migration applied
        var noWorker = Find(report, "workers.none");
        Assert.Equal(CheckLevel.Problem, noWorker.Level);
        Assert.Contains("worker key", noWorker.Fix);
        Assert.Equal(CheckLevel.Problem, Find(report, "bindings.none").Level);
        Assert.Contains("evaluation runs", Find(report, "bindings.none").Fix);
        Assert.Equal(CheckLevel.Warning, Find(report, "managers").Level);
        Assert.Equal(CheckLevel.Problem, report.Overall);
        Assert.Equal(ContractInfo.Version, report.ServerContractVersion);
    }

    [Fact]
    public async Task Storage_is_checked_by_really_writing_and_a_default_location_is_called_out()
    {
        var good = await Checks().RunAsync();
        Assert.Equal(CheckLevel.Ok, Find(good, "storage.drawings").Level);
        Assert.Contains("free", Find(good, "storage.drawings").Detail);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "drawings"), ".status-*"));        // the probe file is removed

        var defaults = await Checks(new DuctworkOptions()).RunAsync();
        Assert.Equal(CheckLevel.Warning, Find(defaults, "storage.drawings").Level);
        Assert.Contains("ArtifactRoot", Find(defaults, "storage.drawings").Fix);
        Assert.Equal(CheckLevel.Warning, Find(defaults, "storage.archive").Level);
        Assert.Contains("ArchiveRoot", Find(defaults, "storage.archive").Fix);
    }

    [Fact]
    public async Task A_folder_that_cannot_be_written_is_a_problem_that_names_the_setting()
    {
        Directory.CreateDirectory(_root);
        var blocker = Path.Combine(_root, "a-file");
        File.WriteAllText(blocker, "x");                                                        // a folder cannot be made beneath a file

        var report = await Checks(new DuctworkOptions { ArtifactRoot = Path.Combine(blocker, "drawings"), ArchiveRoot = Path.Combine(_root, "archive") }).RunAsync();

        var check = Find(report, "storage.drawings");
        Assert.Equal(CheckLevel.Problem, check.Level);
        Assert.Contains("ArtifactRoot", check.Fix);
        Assert.Equal(CheckLevel.Ok, Find(report, "storage.archive").Level);                    // one bad folder does not hide the other
    }

    [Fact]
    public async Task A_connected_worker_and_a_bound_task_type_turn_those_checks_green_and_mismatches_are_flagged()
    {
        var consumer = 9100 + Random.Shared.Next(1, 800);
        var name = "check-" + Guid.NewGuid().ToString("N")[..6];
        var served = "served-" + Guid.NewGuid().ToString("N")[..6];
        var unserved = "unserved-" + Guid.NewGuid().ToString("N")[..6];
        await _h.Registry.RecordHandshakeAsync(consumer, name, new WorkerHello(ContractInfo.Version, "1.2.3", "box-1", 2, [served, "fake-detect"]), AuditContext.ForWorker(name));
        var producer = await _h.ProducerAsync(ProducerRef.Algorithm("check-" + Guid.NewGuid().ToString("N")[..6], "1.0", "h"));
        var run = await _h.EvalRunAsync(producer);
        var admin = AuditContext.ForUser(Admin, sessionId: "setup", isAdmin: true);
        await _h.BindingRepo.BindAsync(served, producer, run, false, 3, admin);
        await _h.BindingRepo.BindAsync(unserved, producer, run, false, 3, admin);

        var report = await Checks(tool: Tool()).RunAsync();

        Assert.Equal(CheckLevel.Ok, Find(report, "workers.online").Level);
        Assert.Contains(name, Find(report, "workers.online").Detail);
        Assert.Contains("1.2.3", Find(report, "workers.online").Detail);
        Assert.Equal(CheckLevel.Ok, Find(report, "bindings.on").Level);
        Assert.Contains(unserved, Find(report, "bindings.unserved").Detail);                   // bound, but no online worker can do it
        Assert.DoesNotContain(served, Find(report, "bindings.unserved").Detail);
        Assert.Equal(CheckLevel.Warning, Find(report, "workers.fake").Level);                  // the test handler must never run on a real site
        Assert.Contains("EnableFakeHandler", Find(report, "workers.fake").Fix);

        // The tests in this class share a database and the first one expects a site with no worker and nothing switched on, so put it back.
        await db.ExecAsync("DELETE FROM ductwork.WorkerInstance WHERE WorkerName = @n;", ("@n", name));
        await _h.BindingRepo.RetireAsync(served, admin);
        await _h.BindingRepo.RetireAsync(unserved, admin);
    }

    [Fact]
    public async Task The_tool_being_missing_disabled_or_open_is_reported_for_what_it_is()
    {
        Assert.Equal(CheckLevel.Problem, Find(await Checks(tool: null).RunAsync(), "tool.missing").Level);
        Assert.Equal(CheckLevel.Problem, Find(await Checks(tool: Tool(enabled: false)).RunAsync(), "tool.disabled").Level);
        Assert.Equal(CheckLevel.Ok, Find(await Checks(tool: Tool()).RunAsync(), "tool.access").Level);
        var open = Find(await Checks(tool: Tool(mode: ToolAccessMode.OpenToAllAuthenticated)).RunAsync(), "tool.access");
        Assert.Equal(CheckLevel.Info, open.Level);
        Assert.Contains("every signed-in user", open.Detail);
    }

    [Fact]
    public async Task Settings_are_described_without_showing_any_secret()
    {
        var report = await Checks(tool: Tool()).RunAsync();

        Assert.Equal(CheckLevel.Info, Find(report, "settings.vision").Level);
        Assert.Contains("hosted vision is off", Find(report, "settings.vision").Title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("by hand", Find(report, "settings.migrations").Title);
        Assert.Contains("5,000", Find(report, "settings.paging").Detail);
        Assert.DoesNotContain(report.Checks, c => c.Detail.Contains("Password", StringComparison.OrdinalIgnoreCase) || c.Detail.Contains("Server=", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_database_that_cannot_be_reached_is_a_problem_in_the_report_not_an_exception()
    {
        var broken = new StatusRepository(_ => throw new InvalidOperationException("the database is down"));

        var report = await Checks(status: broken).RunAsync();

        Assert.Equal(CheckLevel.Problem, report.Overall);
        Assert.Contains(report.Checks, c => c.Id == "database.unavailable" && c.Detail.Contains("the database is down"));
        Assert.Equal(CheckLevel.Ok, Find(report, "storage.drawings").Level);                   // what can still be checked still is
    }

    [Fact]
    public void The_status_api_is_for_administrators_only()
    {
        var authorize = typeof(DuctworkStatusController).GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>().Single();
        Assert.Equal("AdminOnly", authorize.Policy);

        var page = typeof(DuctworkAppController).GetMethod(nameof(DuctworkAppController.Status))!;
        Assert.Equal("AdminOnly", page.GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>().Single().Policy);
    }

    [Fact]
    public async Task An_archive_that_keeps_failing_for_want_of_a_permission_is_flagged_with_what_to_grant()
    {
        var id = await _h.NewJobAsync();
        await _h.JobRepo.CloseAsync(id, "Status test.", AuditContext.ForUser(Owner, sessionId: "setup"));
        var op = await _h.Archives.RequestArchiveAsync(id, AIToolbox.Ductwork.Core.Archive.ArchiveKind.ZipOnly, null, AuditContext.ForUser(Owner, sessionId: "setup"));
        await db.ExecAsync("UPDATE ductwork.ArchiveOperation SET Attempt = 1, Message = @m WHERE OperationId = @o;",
            ("@m", (object?)"Will try again: Cannot find the object \"ductwork.Entity\" because it does not exist or you do not have permissions."), ("@o", (object?)op.OperationId));

        var report = await Checks(tool: Tool()).RunAsync();

        var check = Find(report, "flight.archive-retrying");
        Assert.Equal(CheckLevel.Warning, check.Level);
        Assert.Contains("do not have permissions", check.Detail);
        Assert.Contains("ALTER on the ductwork schema", check.Fix);
        Assert.DoesNotContain(report.Checks, c => c.Id == "flight.ok");                          // not "nothing is stuck"
    }
}
