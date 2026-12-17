using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AIToolbox.Web.Data;
using AIToolbox.Web.Ductwork;
using AIToolbox.Web.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace AIToolbox.Web.Docs;

public sealed record DocsSetupReport(CheckLevel Overall, bool SchemaReady, IReadOnlyList<StatusCheck> Checks);

/// <summary>
/// The setup checklist at the top of Admin &gt; Document Q&amp;A: what still has to be done before a knowledge base can sync and be asked.
/// Each group is checked on its own, so one failure (the schema not existing yet, say) never hides the answers that can still be given.
/// Secrets are never shown, only whether they are set.
/// </summary>
public sealed class DocsStatusChecks(
    DocsDb db,
    DocsRepository repository,
    DocsResources resources,
    IPlatformRepository platform,
    IOptions<DocsOptions> options)
{
    public async Task<DocsSetupReport> RunAsync(CancellationToken ct)
    {
        var checks = new List<StatusCheck>();
        var schemaReady = await Guard(checks, "database", "Database", () => DatabaseAsync(checks, ct));
        await Guard(checks, "resources", "Azure and SharePoint", () => ResourcesAsync(checks, ct));
        if (schemaReady)
        {
            await Guard(checks, "kbs", "Knowledge bases", () => KnowledgeBasesAsync(checks, ct));
        }

        var opts = options.Value;
        if (!opts.SyncEnabled)
        {
            checks.Add(new StatusCheck("settings.sync", "Settings", "Background sync is switched off", CheckLevel.Warning,
                "Docs:SyncEnabled is false, so no knowledge base reads SharePoint or indexes anything, even with Sync now.",
                "Set Docs:SyncEnabled to true and restart the site."));
        }

        var overall = checks.Any(c => c.Level == CheckLevel.Problem) ? CheckLevel.Problem
            : checks.Any(c => c.Level == CheckLevel.Warning) ? CheckLevel.Warning : CheckLevel.Ok;
        return new DocsSetupReport(overall, schemaReady, checks);
    }

    private static async Task<bool> Guard(List<StatusCheck> checks, string id, string group, Func<Task<bool>> body)
    {
        try { return await body(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            checks.Add(new StatusCheck(id + ".unavailable", group, $"{group} could not be checked", CheckLevel.Problem,
                $"{ex.GetType().Name}: {ex.Message}", "Look at the server log for the full error."));
            return false;
        }
    }

    private static Task<bool> Guard(List<StatusCheck> checks, string id, string group, Func<Task> body) =>
        Guard(checks, id, group, async () => { await body(); return true; });

    // ---- database ----

    private async Task<bool> DatabaseAsync(List<StatusCheck> checks, CancellationToken ct)
    {
        var known = DocsMigrationService.CreateRunner().Migrations.Select(m => m.Version).ToList();
        var exists = await db.ScalarAsync<int>("SELECT CASE WHEN OBJECT_ID('docs.SchemaVersion', 'U') IS NULL THEN 0 ELSE 1 END;", ct) == 1;
        if (!exists)
        {
            checks.Add(new StatusCheck("schema", "Database", "The Document Q&A tables have not been created", CheckLevel.Problem,
                "Publishing the site doesn't create them: Docs:RunMigrationsOnStartup is off on purpose, so a deploy never changes the database by itself.",
                "Press Apply database schema below (it adds the docs schema and a disabled 'Controls Manuals' knowledge base; nothing existing is changed), "
                + "or set Docs:RunMigrationsOnStartup to true and restart the site once."));
            return false;
        }

        var applied = await db.QueryAsync("SELECT Version FROM docs.SchemaVersion;", r => r.GetInt32(0), ct);
        var pending = known.Except(applied).ToList();
        if (pending.Count > 0)
        {
            checks.Add(new StatusCheck("schema", "Database", "The Document Q&A tables are behind this version of the site", CheckLevel.Problem,
                $"Not applied yet: {string.Join(", ", pending)}.", "Press Apply database schema below."));
            return false;
        }

        checks.Add(new StatusCheck("schema", "Database", "Database tables are current", CheckLevel.Ok, $"All {known.Count} migration(s) applied."));
        return true;
    }

    // ---- external resources and certificate ----

    private async Task ResourcesAsync(List<StatusCheck> checks, CancellationToken ct)
    {
        // Shared by every knowledge base: these are our own Azure resources, not tied to either Microsoft 365 tenant.
        (string Id, string Name, Func<CancellationToken, Task> Load)[] services =
        [
            ("documentintelligence", "Azure Document Intelligence", resources.GetDocumentIntelligenceAsync),
            ("embeddings", "Azure OpenAI embeddings", resources.GetEmbeddingsAsync),
            ("search", "Azure AI Search", resources.GetSearchAsync)
        ];

        var missing = 0;
        foreach (var service in services)
        {
            try { await service.Load(ct); }
            catch (DocsNotConfiguredException ex)
            {
                missing++;
                checks.Add(new StatusCheck("resource." + service.Id, "Azure and SharePoint", $"{service.Name} is not set up", CheckLevel.Problem,
                    ex.Message, "Add it on Admin > External Resources."));
            }
        }

        if (missing == 0)
        {
            checks.Add(new StatusCheck("resources", "Azure and SharePoint", "Document Intelligence, embeddings and AI Search are configured", CheckLevel.Ok,
                "Shared by every knowledge base. Whether they accept the keys shows in the first sync run."));
        }

        // SharePoint: one app registration per Microsoft 365 tenant, each assigned to knowledge bases individually.
        var graphResources = await resources.GetGraphResourcesAsync(ct);
        if (graphResources.All(r => !r.IsEnabled))
        {
            checks.Add(new StatusCheck("resource.graph", "Azure and SharePoint", "SharePoint (Graph) app registration is not set up", CheckLevel.Problem,
                graphResources.Count == 0 ? "No SharePoint (Graph) credential exists." : "Every SharePoint (Graph) credential is disabled.",
                "Add one per Microsoft 365 tenant on Admin > External Resources (tenant id, app id, certificate thumbprint)."));
            return;
        }

        foreach (var resource in graphResources.Where(r => r.IsEnabled))
        {
            GraphAppSettings graph;
            try { graph = DocsResources.ReadGraphApp(resource); }
            catch (DocsNotConfiguredException ex)
            {
                checks.Add(new StatusCheck($"resource.graph.{resource.Id}", "Azure and SharePoint", $"SharePoint credential '{resource.DisplayName}' is incomplete", CheckLevel.Problem,
                    ex.Message, "Fix it on Admin > External Resources."));
                continue;
            }

            // The certificate is the step most likely to be half done: installed, but without the private key, or with a key the site can't read.
            checks.Add(CertificateCheck(resource, graph.CertificateThumbprint));
        }
    }

    private static StatusCheck CertificateCheck(ExternalResource resource, string thumbprint)
    {
        var id = $"certificate.{resource.Id}";
        var name = $"'{resource.DisplayName}'";
        try
        {
            using var certificate = GraphDriveClient.LoadCertificate(thumbprint);
            using var key = (AsymmetricAlgorithm?)certificate.GetRSAPrivateKey() ?? certificate.GetECDsaPrivateKey();
            if (key is RSA rsa) rsa.SignData([1, 2, 3], HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            else if (key is ECDsa ecdsa) ecdsa.SignData([1, 2, 3], HashAlgorithmName.SHA256);
            else throw new CryptographicException("The certificate's key type is not supported.");

            var expires = certificate.NotAfter.ToUniversalTime();
            var daysLeft = (expires - DateTime.UtcNow).TotalDays;
            return daysLeft < 0
                ? new StatusCheck(id, "Azure and SharePoint", $"The certificate for SharePoint credential {name} has expired", CheckLevel.Problem,
                    $"Expired {expires:yyyy-MM-dd}.", "Install a new certificate, upload it to the app registration and update the thumbprint.")
                : new StatusCheck(id, "Azure and SharePoint", $"SharePoint credential {name}: certificate installed and usable", CheckLevel.Ok,
                    $"Found with a readable private key; expires {expires:yyyy-MM-dd}." + (daysLeft < 30 ? " Renew it soon." : ""),
                    daysLeft < 30 ? "Install a new certificate, upload it to the app registration and update the thumbprint." : null);
        }
        catch (DocsNotConfiguredException ex)
        {
            return new StatusCheck(id, "Azure and SharePoint", $"The certificate for SharePoint credential {name} isn't installed on this server", CheckLevel.Problem,
                ex.Message, "Import the .pfx (with its private key) into Local Computer > Personal on the web server.");
        }
        catch (CryptographicException ex)
        {
            return new StatusCheck(id, "Azure and SharePoint", $"The site can't use the private key of SharePoint credential {name}'s certificate", CheckLevel.Problem,
                ex.Message, "In certlm.msc, right-click the certificate > All Tasks > Manage Private Keys, and give the app pool identity (IIS AppPool\\<pool name>) Read.");
        }
    }

    // ---- knowledge bases and their access tools ----

    private async Task KnowledgeBasesAsync(List<StatusCheck> checks, CancellationToken ct)
    {
        var kbs = await repository.GetKnowledgeBasesAsync(ct);
        if (kbs.Count == 0)
        {
            checks.Add(new StatusCheck("kbs", "Knowledge bases", "No knowledge bases yet", CheckLevel.Warning, "Nothing will be synced.", "Add one with Add knowledge base."));
            return;
        }

        var graphResources = await resources.GetGraphResourcesAsync(ct);
        foreach (var kb in kbs)
        {
            var group = $"Knowledge base: {kb.DisplayName}";
            if (!kb.IsEnabled)
            {
                checks.Add(new StatusCheck($"kb.{kb.KbKey}.enabled", group, "Not enabled", CheckLevel.Warning,
                    "A disabled knowledge base is never synced or offered to users.", "Edit it and tick Enabled once the services above are set up."));
            }

            // Never another tenant's credential as a fallback: a knowledge base without its own can't sync.
            try
            {
                await resources.GetGraphAppAsync(kb, ct);
                var credential = graphResources.First(r => r.Id == kb.GraphResourceId);
                checks.Add(new StatusCheck($"kb.{kb.KbKey}.graph", group, $"Syncs with SharePoint credential '{credential.DisplayName}'", CheckLevel.Ok,
                    $"{kb.SiteUrl} is read with this app registration. If the site is in another Microsoft 365 tenant, the first sync fails with access denied."));
            }
            catch (DocsNotConfiguredException ex)
            {
                checks.Add(new StatusCheck($"kb.{kb.KbKey}.graph", group, "No usable SharePoint credential", kb.IsEnabled ? CheckLevel.Problem : CheckLevel.Warning,
                    ex.Message, "Edit the knowledge base and choose the SharePoint credential registered in the site's Microsoft 365 tenant."));
            }

            var tool = await platform.GetToolAsync(kb.ToolKey, ct);
            if (tool is null)
            {
                checks.Add(new StatusCheck($"kb.{kb.KbKey}.tool", group, $"Access tool {kb.ToolKey} is missing", CheckLevel.Problem,
                    "Nobody can be granted access.", "Edit the knowledge base and save it; that creates the tool."));
                continue;
            }

            var problems = new List<string>();
            if (!tool.IsEnabled) problems.Add("the tool is disabled");
            if (tool.ActiveProviderId is null) problems.Add("no AI provider is assigned");
            var granted = tool.AccessMode == ToolAccessMode.OpenToAllAuthenticated
                ? -1
                : (await platform.GetAllowListAsync(tool.ToolKey, ct)).Count(e => e.IsEnabled);
            if (granted == 0) problems.Add("nobody is granted access");

            checks.Add(problems.Count == 0
                ? new StatusCheck($"kb.{kb.KbKey}.tool", group, "Users can ask it", CheckLevel.Ok,
                    $"Tool {tool.ToolKey} is enabled with provider {tool.ActiveProviderName}; " + (granted < 0 ? "open to everyone signed in." : $"{granted} user(s) granted."))
                : new StatusCheck($"kb.{kb.KbKey}.tool", group, "Users can't ask it yet", kb.IsEnabled ? CheckLevel.Problem : CheckLevel.Warning,
                    $"Tool {tool.ToolKey}: {string.Join(", ", problems)}.", "Fix it on Admin > Tools."));
        }
    }
}
