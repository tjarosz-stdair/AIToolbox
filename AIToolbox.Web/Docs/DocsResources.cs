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

    public async Task<GraphAppSettings> GetGraphAppAsync(CancellationToken ct)
    {
        var (config, _) = await LoadAsync(ExternalResourceType.SharePointGraph, needsKey: false, ct);
        return new GraphAppSettings(
            RequiredString(config, "tenantId", ExternalResourceType.SharePointGraph),
            RequiredString(config, "clientId", ExternalResourceType.SharePointGraph),
            RequiredString(config, "certificateThumbprint", ExternalResourceType.SharePointGraph));
    }

    /// <summary>Which of the four resources are missing, for the status page. Empty when everything is configured.</summary>
    public async Task<IReadOnlyList<string>> GetMissingAsync(CancellationToken ct)
    {
        var missing = new List<string>();
        foreach (var check in new Func<CancellationToken, Task>[]
                 {
                     GetGraphAppAsync, GetDocumentIntelligenceAsync, GetEmbeddingsAsync, GetSearchAsync
                 })
        {
            try { await check(ct); }
            catch (DocsNotConfiguredException ex) { missing.Add(ex.Message); }
        }

        return missing;
    }

    private async Task<(JsonElement Config, string? Key)> LoadAsync(ExternalResourceType type, bool needsKey, CancellationToken ct)
    {
        var resource = await resources.GetEnabledByTypeAsync(type, ct)
            ?? throw new DocsNotConfiguredException($"No enabled '{type}' resource in Admin > External Resources.");

        JsonElement config;
        try
        {
            config = JsonDocument.Parse(string.IsNullOrWhiteSpace(resource.ConfigJson) ? "{}" : resource.ConfigJson).RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new DocsNotConfiguredException($"The '{type}' resource's settings are not valid JSON; open and save it in Admin > External Resources.");
        }

        string? key = null;
        if (needsKey)
        {
            key = secrets.Unprotect(resource.SecretCipherText);
            if (string.IsNullOrWhiteSpace(key))
                throw new DocsNotConfiguredException($"The '{type}' resource has no key stored.");
        }

        return (config, key);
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
