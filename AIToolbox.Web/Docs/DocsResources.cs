using System.Text.Json;
using AIToolbox.Web.Data;
using AIToolbox.Web.Models;
using AIToolbox.Web.Security;

namespace AIToolbox.Web.Docs;

public sealed record DocumentIntelligenceSettings(Uri Endpoint, string Key);

public sealed record EmbeddingSettings(Uri Endpoint, string Deployment, int Dimensions, string Key);

public sealed record SearchSettings(Uri Endpoint, string IndexName, string Key);

public sealed record GraphAppSettings(string TenantId, string ClientId, string CertificateThumbprint);

/// <summary>A Document Q&amp;A resource is missing, disabled or incomplete. The message says which, for the admin pages and logs.</summary>
public sealed class DocsNotConfiguredException(string message) : InvalidOperationException(message);

/// <summary>
/// Reads Document Q&amp;A's Azure and SharePoint settings from Admin &gt; External Resources, where the keys are stored
/// encrypted. Each call reads the current row, so a changed key takes effect without a restart.
/// </summary>
public sealed class DocsResources(IExternalResourceRepository resources, ISecretProtector secrets)
{
    public async Task<DocumentIntelligenceSettings> GetDocumentIntelligenceAsync(CancellationToken ct)
    {
        var (config, key) = await LoadAsync(ExternalResourceType.AzureDocumentIntelligence, needsKey: true, ct);
        return new DocumentIntelligenceSettings(RequiredUri(config, "endpoint", ExternalResourceType.AzureDocumentIntelligence), key!);
    }

    public async Task<EmbeddingSettings> GetEmbeddingsAsync(CancellationToken ct)
    {
        var (config, key) = await LoadAsync(ExternalResourceType.AzureOpenAiEmbeddings, needsKey: true, ct);
        var dimensions = config.TryGetProperty("dimensions", out var d) && d.TryGetInt32(out var value) ? value : 3072;
        return new EmbeddingSettings(
            RequiredUri(config, "endpoint", ExternalResourceType.AzureOpenAiEmbeddings),
            RequiredString(config, "deployment", ExternalResourceType.AzureOpenAiEmbeddings),
            dimensions,
            key!);
    }

    public async Task<SearchSettings> GetSearchAsync(CancellationToken ct)
    {
        var (config, key) = await LoadAsync(ExternalResourceType.AzureAiSearch, needsKey: true, ct);
        return new SearchSettings(
            RequiredUri(config, "endpoint", ExternalResourceType.AzureAiSearch),
            RequiredString(config, "indexName", ExternalResourceType.AzureAiSearch),
            key!);
    }

    /// <summary>
    /// The SharePoint (Graph) app registration a knowledge base syncs with. Each Microsoft 365 tenant (kochair.com, stdair.com)
    /// has its own, so this is always the knowledge base's assigned resource: never "the first one", and never another tenant's
    /// credential as a fallback, which would fail with a confusing 403 at best.
    /// </summary>
    public async Task<GraphAppSettings> GetGraphAppAsync(KnowledgeBase kb, CancellationToken ct)
    {
        if (kb.GraphResourceId is not int id)
            throw new DocsNotConfiguredException($"Knowledge base '{kb.DisplayName}' has no SharePoint credential chosen; edit it and pick one.");

        var resource = await resources.GetByIdAsync(id, ct);
        if (resource is null || resource.ResourceType != ExternalResourceType.SharePointGraph)
            throw new DocsNotConfiguredException($"Knowledge base '{kb.DisplayName}' uses SharePoint credential #{id}, which no longer exists in Admin > External Resources; edit the knowledge base and pick another.");
        if (!resource.IsEnabled)
            throw new DocsNotConfiguredException($"Knowledge base '{kb.DisplayName}' uses SharePoint credential '{resource.DisplayName}', which is disabled in Admin > External Resources.");

        return ReadGraphApp(resource);
    }

    /// <summary>Every SharePoint (Graph) resource, enabled or not, for the knowledge-base form and the setup checklist.</summary>
    public async Task<IReadOnlyList<ExternalResource>> GetGraphResourcesAsync(CancellationToken ct) =>
        (await resources.GetAllAsync(includeDisabled: true, ct)).Where(r => r.ResourceType == ExternalResourceType.SharePointGraph).ToList();

    /// <summary>Reads one SharePoint (Graph) resource's tenant, app and certificate; throws <see cref="DocsNotConfiguredException"/> naming what's missing.</summary>
    public static GraphAppSettings ReadGraphApp(ExternalResource resource)
    {
        var config = ParseConfig(resource);
        string Field(string name) => config.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : throw new DocsNotConfiguredException($"SharePoint credential '{resource.DisplayName}' is missing '{name}' in its settings.");
        return new GraphAppSettings(Field("tenantId"), Field("clientId"), Field("certificateThumbprint"));
    }

    private async Task<(JsonElement Config, string? Key)> LoadAsync(ExternalResourceType type, bool needsKey, CancellationToken ct)
    {
        var resource = await resources.GetEnabledByTypeAsync(type, ct)
            ?? throw new DocsNotConfiguredException($"No enabled '{type}' resource in Admin > External Resources.");

        var config = ParseConfig(resource);

        string? key = null;
        if (needsKey)
        {
            key = secrets.Unprotect(resource.SecretCipherText);
            if (string.IsNullOrWhiteSpace(key))
                throw new DocsNotConfiguredException($"The '{type}' resource has no key stored.");
        }

        return (config, key);
    }

    private static JsonElement ParseConfig(ExternalResource resource)
    {
        try
        {
            return JsonDocument.Parse(string.IsNullOrWhiteSpace(resource.ConfigJson) ? "{}" : resource.ConfigJson).RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new DocsNotConfiguredException($"The '{resource.DisplayName}' resource's settings are not valid JSON; open and save it in Admin > External Resources.");
        }
    }

    private static string RequiredString(JsonElement config, string name, ExternalResourceType type) =>
        config.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : throw new DocsNotConfiguredException($"The '{type}' resource is missing its '{name}' setting.");

    private static Uri RequiredUri(JsonElement config, string name, ExternalResourceType type) =>
        Uri.TryCreate(RequiredString(config, name, type), UriKind.Absolute, out var uri)
            ? uri
            : throw new DocsNotConfiguredException($"The '{type}' resource's '{name}' is not a valid URL.");
}
