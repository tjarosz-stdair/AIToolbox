using AIToolbox.Ductwork.Contracts;
using AIToolbox.Ductwork.Core.Data;
using AIToolbox.Ductwork.Core.Jobs;
using AIToolbox.Ductwork.Core.Llm;
using AIToolbox.Ductwork.Core.Status;
using AIToolbox.Ductwork.Core.Tasks;
using AIToolbox.Web.Data;
using AIToolbox.Web.Models;
using Microsoft.Extensions.Options;

namespace AIToolbox.Web.Ductwork;

public enum CheckLevel { Ok, Info, Warning, Problem }

/// <summary>One thing an administrator needs to know about whether this instance is ready: what was found, and if it is not right, what to do.</summary>
public sealed record StatusCheck(string Id, string Group, string Title, CheckLevel Level, string Detail, string? Fix = null);

public sealed record StatusChecksReport(DateTime AsOfUtc, CheckLevel Overall, IReadOnlyList<StatusCheck> Checks, string ServerContractVersion);

/// <summary>
/// The readiness checks behind the administrator's status page. Each answers one question a person bringing the site up would otherwise have to
/// find out by trying things: is the schema applied, can the app write where drawings go, is a worker connected, is anything switched on, can
/// anyone get in. A check that cannot be made says so and never reports "fine". Secrets are never shown: only whether they are set.
/// </summary>
public sealed class DuctworkStatusChecks(
    StatusRepository status, WorkerRegistry workers, TaskBindingRepository bindings, ToolPermissionRepository permissions, VisionRepository vision, IPlatformRepository platform,
    IOptions<DuctworkOptions> options, IHostEnvironment env)
{
    private const long WarnFreeBytes = 10L * 1024 * 1024 * 1024;
    private const long ProblemFreeBytes = 1L * 1024 * 1024 * 1024;

    public async Task<StatusChecksReport> RunAsync(CancellationToken ct = default)
    {
        var checks = new List<StatusCheck>();
        var opts = options.Value;

        // Each group is asked on its own so one failing question (the database being down, say) does not hide the answers that can still be given.
        await Guard(checks, "database", "Database", () => DatabaseAsync(checks, ct));
        Storage(checks, opts);
        await Guard(checks, "workers", "Workers", () => WorkersAndBindingsAsync(checks, ct));
        await Guard(checks, "people", "People", () => PeopleAsync(checks, ct));
        await Guard(checks, "flight", "Work in flight", () => InFlightAsync(checks, ct));
        await Guard(checks, "settings", "Settings", () => SettingsAsync(checks, opts, ct));

        var overall = checks.Any(c => c.Level == CheckLevel.Problem) ? CheckLevel.Problem : checks.Any(c => c.Level == CheckLevel.Warning) ? CheckLevel.Warning : CheckLevel.Ok;
        return new StatusChecksReport(DateTime.UtcNow, overall, checks, ContractInfo.Version);
    }

    private static async Task Guard(List<StatusCheck> checks, string id, string group, Func<Task> body)
    {
        try { await body(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            checks.Add(new StatusCheck(id + ".unavailable", group, $"{group} could not be checked", CheckLevel.Problem,
                $"The check failed: {ex.GetType().Name}: {ex.Message}", "If the ductwork schema is not applied yet, apply it first. Otherwise look at the server log."));
        }
    }

    // ------------------------------------------------------------------ database

    private async Task DatabaseAsync(List<StatusCheck> checks, CancellationToken ct)
    {
        var facts = await status.GetFactsAsync(ct);
        var known = new MigrationRunner().Migrations.Select(m => m.Version).ToList();
        var pending = known.Except(facts.AppliedVersions).ToList();
        var unknown = facts.AppliedVersions.Except(known).ToList();

        if (pending.Count > 0)
            checks.Add(new StatusCheck("schema", "Database", "Database schema is behind this version of the app", CheckLevel.Problem,
                $"{pending.Count} migration(s) have not been applied: {string.Join(", ", pending)}. Features that need them will fail.",
                "Apply them as a deliberate step: evalcli migrate --yes with DUCTWORK_SQL pointing at this database. Migrations are additive."));
        else if (unknown.Count > 0)
            checks.Add(new StatusCheck("schema", "Database", "Database schema is newer than this version of the app", CheckLevel.Warning,
                $"The database has migration(s) this app does not know: {string.Join(", ", unknown)}. The app may be older than the schema.", "Deploy the matching version of the app."));
        else
            checks.Add(new StatusCheck("schema", "Database", "Database schema is current", CheckLevel.Ok, $"All {known.Count} migrations are applied."));
    }

    // ------------------------------------------------------------------ storage

    private void Storage(List<StatusCheck> checks, DuctworkOptions opts)
    {
        checks.Add(FolderCheck("storage.drawings", "Drawings folder", DuctworkPaths.ArtifactRoot(opts, env), DuctworkPaths.ArtifactRootIsDefault(opts), "Ductwork:ArtifactRoot"));
        checks.Add(FolderCheck("storage.archive", "Archive folder", DuctworkPaths.ArchiveRoot(opts, env), DuctworkPaths.ArchiveRootIsDefault(opts), "Ductwork:ArchiveRoot"));
    }

    /// <summary>Whether the app can really write to the folder (a file is created and removed), how much room is left, and whether it is the default inside the app.</summary>
    private static StatusCheck FolderCheck(string id, string title, string path, bool isDefault, string setting)
    {
        try
        {
            Directory.CreateDirectory(path);
            var probe = Path.Combine(path, ".status-" + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch (Exception ex)
        {
            return new StatusCheck(id, "Storage", $"{title} cannot be written", CheckLevel.Problem, $"{path}: {ex.GetType().Name}: {ex.Message}",
                $"Create the folder and give the app pool's identity modify rights, or point {setting} somewhere it can write.");
        }

        string free;
        var level = CheckLevel.Ok;
        try
        {
            var bytes = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;
            free = $"{bytes / 1024.0 / 1024 / 1024:0.#} GB free";
            if (bytes < ProblemFreeBytes) level = CheckLevel.Problem;
            else if (bytes < WarnFreeBytes) level = CheckLevel.Warning;
        }
        catch (Exception)
        {
            free = "free space could not be read (a network path, perhaps)";
        }

        if (level != CheckLevel.Ok)
            return new StatusCheck(id, "Storage", $"{title} is running low on space", level, $"{path}: {free}.", "Free space or move it to larger storage.");
        if (isDefault)
            return new StatusCheck(id, "Storage", $"{title} is in the default place inside the app", CheckLevel.Warning,
                $"{path}: {free}. Drawings and archives are kept in the app's own folder, which a redeploy or a restore of the app can replace.",
                $"Set {setting} to storage that is backed up and has room, outside the app folder.");
        return new StatusCheck(id, "Storage", $"{title} is writable", CheckLevel.Ok, $"{path}: {free}.");
    }

    // ------------------------------------------------------------------ workers and what is switched on

    private async Task WorkersAndBindingsAsync(List<StatusCheck> checks, CancellationToken ct)
    {
        var all = await workers.ListAsync(cancellationToken: ct);
        var online = all.Where(w => w.Status == WorkerStatus.Online).ToList();

        if (all.Count == 0)
            checks.Add(new StatusCheck("workers.none", "Workers", "No worker has ever connected", CheckLevel.Problem,
                "Detection and sheet reading run on a worker. Without one, queued work waits for ever.",
                "Create a worker key on the Ductwork settings page, install the worker service and give it the key and this site's address."));
        else if (online.Count == 0)
            checks.Add(new StatusCheck("workers.offline", "Workers", "No worker is online", CheckLevel.Problem,
                $"{all.Count} worker(s) have connected before; none has been heard from in the last minute. Last seen: {string.Join(", ", all.Select(w => $"{w.WorkerName} {Ago(w.SecondsSinceSeen)}"))}.",
                "Check that the worker service is running on its machine and can reach this site."));
        else
            checks.Add(new StatusCheck("workers.online", "Workers", $"{online.Count} worker(s) online", CheckLevel.Ok,
                string.Join("; ", online.Select(w => $"{w.WorkerName} on {w.HostName ?? "?"} (version {w.WorkerVersion ?? "?"}, {w.RunningTasks} running)"))));

        foreach (var w in all.Where(w => w.Status is WorkerStatus.Draining or WorkerStatus.Drained))
            checks.Add(new StatusCheck("workers.draining." + w.WorkerInstanceId, "Workers", $"{w.WorkerName} is {w.Status.ToString().ToLowerInvariant()}", CheckLevel.Info,
                "It takes no new work.", "Resume it from the Workers card when the upgrade is done."));

        var active = (await bindings.ListAsync(cancellationToken: ct)).Where(b => b.IsActive).ToList();
        if (active.Count == 0)
        {
            checks.Add(new StatusCheck("bindings.none", "Detection", "No kind of work is switched on", CheckLevel.Problem,
                "A task type can be queued only after an administrator binds it to a producer that has been measured against checked drawings. Until then the Run buttons do not appear.",
                "Record evaluation runs (evalcli gold-import and record), then bind each task type on the Ductwork settings page. The runbook has the steps."));
        }
        else
        {
            checks.Add(new StatusCheck("bindings.on", "Detection", $"{active.Count} kind(s) of work switched on", CheckLevel.Ok, string.Join(", ", active.Select(b => b.TaskType).Order())));
            var offered = online.SelectMany(w => w.TaskTypes).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unserved = active.Where(b => !offered.Contains(b.TaskType)).Select(b => b.TaskType).Order().ToList();
            if (online.Count > 0 && unserved.Count > 0)
                checks.Add(new StatusCheck("bindings.unserved", "Detection", "Some switched-on work has no worker that can do it", CheckLevel.Warning,
                    $"No online worker offers: {string.Join(", ", unserved)}. Work queued for these will wait.", "Update the worker to a version that has these handlers, or switch the work off."));
            var unbound = offered.Where(t => active.All(b => !string.Equals(b.TaskType, t, StringComparison.OrdinalIgnoreCase))).Order().ToList();
            if (unbound.Count > 0)
                checks.Add(new StatusCheck("bindings.unbound", "Detection", "Workers offer work that is not switched on", CheckLevel.Info,
                    $"Offered but not bound: {string.Join(", ", unbound)}. They cannot be run until bound.", null));
        }

        if (online.Any(w => w.TaskTypes.Contains("fake-detect", StringComparer.OrdinalIgnoreCase)))
            checks.Add(new StatusCheck("workers.fake", "Workers", "A worker has the test handler turned on", CheckLevel.Warning,
                "fake-detect invents detections so the pipeline can be exercised. It must never run on a real site.", "Turn EnableFakeHandler off in the worker's settings."));

        var facts = await status.GetFactsAsync(ct);
        checks.Add(new StatusCheck("eval.runs", "Detection", $"{facts.EvaluationRuns} evaluation run(s) recorded", facts.EvaluationRuns > 0 ? CheckLevel.Info : CheckLevel.Warning,
            facts.EvaluationRuns > 0 ? "These are what let a detector be switched on." : "None yet, so nothing can be switched on.", facts.EvaluationRuns > 0 ? null : "See the runbook, section on evaluation runs."));
    }

    // ------------------------------------------------------------------ people

    private async Task PeopleAsync(List<StatusCheck> checks, CancellationToken ct)
    {
        var tool = await platform.GetToolAsync(DuctworkTool.ToolKey, ct);
        if (tool is null)
            checks.Add(new StatusCheck("tool.missing", "People", "Ductwork Takeoff is not registered as a tool", CheckLevel.Problem, "Nobody can open it.", "Start the app so the database initializer can register it."));
        else if (!tool.IsEnabled)
            checks.Add(new StatusCheck("tool.disabled", "People", "Ductwork Takeoff is switched off", CheckLevel.Problem, "Nobody can open it while it is disabled.", "Enable it under Tools in the admin area."));
        else
            checks.Add(new StatusCheck("tool.access", "People", "Ductwork Takeoff is enabled", tool.AccessMode == ToolAccessMode.OpenToAllAuthenticated ? CheckLevel.Info : CheckLevel.Ok,
                tool.AccessMode == ToolAccessMode.OpenToAllAuthenticated
                    ? "Open to every signed-in user."
                    : "People need to be approved for it. Add the users who should have it under Tools in the admin area."));

        var managers = await permissions.ListJobManagersAsync(ct);
        checks.Add(managers.Count == 0
            ? new StatusCheck("managers", "People", "Nobody is a Job Manager", CheckLevel.Warning,
                "Job Managers archive and restore any job and see every job's owner and state. Administrators can too, but a manager is useful day to day.", "Grant it on the Ductwork settings page.")
            : new StatusCheck("managers", "People", $"{managers.Count} Job Manager(s)", CheckLevel.Ok, string.Join(", ", managers.Select(m => m.UserEmail))));
    }

    // ------------------------------------------------------------------ work in flight

    private async Task InFlightAsync(List<StatusCheck> checks, CancellationToken ct)
    {
        var f = await status.GetFactsAsync(ct);
        if (f.ExpiredLeases > 0)
            checks.Add(new StatusCheck("flight.leases", "Work in flight", $"{f.ExpiredLeases} task(s) have not reported for over five minutes", CheckLevel.Warning,
                "They are marked running but their worker has gone quiet. The server takes them back and retries them when the lease lapses, if a worker is up.", "Check the worker service and its log."));
        if (f.QueuedOverFiveMinutes > 0)
            checks.Add(new StatusCheck("flight.queued", "Work in flight", $"{f.QueuedOverFiveMinutes} task(s) have waited over five minutes to start", CheckLevel.Warning,
                "That is long for a worker that is online and free.", "Check that a worker offering these task types is online and not draining."));
        if (f.FailedArchiveOperations > 0)
            checks.Add(new StatusCheck("flight.archive", "Work in flight", $"{f.FailedArchiveOperations} job(s) have a failed archive or restore", CheckLevel.Problem,
                "The job is held until it is resolved. The Archives page shows the reason.", "Open Archives, read the problem, and retry or fix the cause."));
        if (f.RetryingArchiveMessages.Count > 0)
            checks.Add(new StatusCheck("flight.archive-retrying", "Work in flight", "An archive or restore is failing and being retried", CheckLevel.Warning,
                string.Join(" | ", f.RetryingArchiveMessages),
                "If the message says an object does not exist or you do not have permissions, the app's database login is missing a grant: restoring an archive needs ALTER on the ductwork schema. The runbook lists the grants."));
        if (f.ExpiredLeases == 0 && f.QueuedOverFiveMinutes == 0 && f.FailedArchiveOperations == 0 && f.RetryingArchiveMessages.Count == 0)
            checks.Add(new StatusCheck("flight.ok", "Work in flight", "Nothing is stuck", CheckLevel.Ok, "No task has gone quiet or waited too long, and no archive has failed."));
    }

    // ------------------------------------------------------------------ settings

    private async Task SettingsAsync(List<StatusCheck> checks, DuctworkOptions opts, CancellationToken ct)
    {
        var policy = await vision.GetPolicyAsync(ct);
        checks.Add(new StatusCheck("settings.vision", "Settings", policy.Enabled ? "Hosted vision is on" : "Hosted vision is off", CheckLevel.Info,
            policy.Enabled ? "Drawing content can leave this server with a person's approval, within the policy's limits." : "No drawing content is sent to a hosted model. This is the safe default."));
        checks.Add(new StatusCheck("settings.migrations", "Settings", opts.RunMigrationsOnStartup ? "Migrations run at startup" : "Migrations are applied by hand", CheckLevel.Info,
            opts.RunMigrationsOnStartup ? "Ductwork:RunMigrationsOnStartup is on, so a deploy changes the database." : "Ductwork:RunMigrationsOnStartup is off. The schema changes only when you apply it."));
        checks.Add(new StatusCheck("settings.paging", "Settings", "Limits", CheckLevel.Info,
            $"Page size up to {opts.ToPaging().MaxPageSize:N0} items; Review holds up to {opts.ToPaging().ReviewMaxItems:N0}; a worker result up to {opts.MaxResultBytes / 1024 / 1024:N0} MB; uploads up to {opts.MaxUploadBytes / 1024 / 1024:N0} MB."));
    }

    private static string Ago(double seconds) =>
        seconds < 90 ? $"{(int)seconds}s ago" : seconds < 5400 ? $"{(int)Math.Round(seconds / 60)} min ago" : seconds < 172800 ? $"{(int)Math.Round(seconds / 3600)} h ago" : $"{(int)Math.Round(seconds / 86400)} days ago";
}
