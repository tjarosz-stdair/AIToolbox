using System.Text.Json;
using AIToolbox.Web.Data;
using AIToolbox.Web.Models;
using AIToolbox.Web.Security;
using AIToolbox.Web.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AIToolbox.Web.Controllers;

/// <summary>
/// Admin CRUD for "External Resources" — configured non-chat, non-MCP bolt-on service
/// integrations (Azure Speech-to-Text is the first). Deliberately its own area, distinct from
/// Providers (chat AI providers/ToolDefinitions) and McpClientCredentials (MCP OAuth secrets).
/// </summary>
[Authorize(Policy = "AdminOnly")]
[Route("Admin/ExternalResources")]
public sealed class ExternalResourcesController : Controller
{
    private readonly IExternalResourceRepository _resources;
    private readonly ISecretProtector _secretProtector;

    public ExternalResourcesController(
        IExternalResourceRepository resources,
        ISecretProtector secretProtector)
    {
        _resources = resources;
        _secretProtector = secretProtector;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        var resources = await _resources.GetAllAsync(includeDisabled: true, cancellationToken);
        return View(resources);
    }

    [HttpGet("Create")]
    public IActionResult Create()
    {
        return View(new ExternalResourceFormViewModel());
    }

    [HttpPost("Create")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(ExternalResourceFormViewModel model, CancellationToken cancellationToken)
    {
        ValidateTypeSpecificFields(model);
        // Unlike Edit (where a blank SubscriptionKey legitimately means "keep the existing
        // secret"), there is no existing secret on Create -- nothing else stops a resource from
        // being saved with an empty (or, as happened here, accidentally garbled) credential.
        // The SharePoint Graph app signs in with a certificate from the server's store, so it has no key to store.
        if (UsesSecret(model.ResourceType) && string.IsNullOrWhiteSpace(model.SubscriptionKey))
        {
            ModelState.AddModelError(nameof(model.SubscriptionKey), "A subscription key/secret is required.");
        }
        if (!ModelState.IsValid)
        {
            return View(model);
        }

        // Most types are looked up as "the enabled one of this type", so a second would be silently ignored. SharePoint is the
        // exception: one app registration per Microsoft 365 tenant, each chosen by id on a Document Q&A knowledge base.
        var existing = await _resources.GetAllAsync(includeDisabled: true, cancellationToken);
        if (!AllowsMultiple(model.ResourceType) && existing.Any(r => r.ResourceType == model.ResourceType))
        {
            ModelState.AddModelError(string.Empty, "A resource of this type is already configured — edit it instead of adding a second one.");
            return View(model);
        }

        var resource = ToResource(model);
        resource.ResourceKey = AllowsMultiple(model.ResourceType)
            ? $"{model.ResourceType}-{Guid.NewGuid():N}"
            : model.ResourceType.ToString();
        if (UsesSecret(model.ResourceType))
        {
            resource.SecretCipherText = _secretProtector.Protect(model.SubscriptionKey);
            resource.SecretLastUpdatedUtc = string.IsNullOrWhiteSpace(model.SubscriptionKey) ? null : DateTime.UtcNow;
        }

        var id = await _resources.CreateAsync(resource, cancellationToken);
        TempData["StatusMessage"] = "External resource created.";
        return RedirectToAction(nameof(Edit), new { id });
    }

    [HttpGet("Edit/{id:int}")]
    public async Task<IActionResult> Edit(int id, CancellationToken cancellationToken)
    {
        var resource = await _resources.GetByIdAsync(id, cancellationToken);
        return resource is null ? NotFound() : View(ToForm(resource));
    }

    [HttpPost("Edit/{id:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, ExternalResourceFormViewModel model, CancellationToken cancellationToken)
    {
        if (id != model.Id)
        {
            return BadRequest();
        }

        var current = await _resources.GetByIdAsync(id, cancellationToken);
        if (current is null)
        {
            return NotFound();
        }

        // The type can't change after creation: knowledge bases refer to a SharePoint credential by id, and every other type is
        // limited to one row, which a type change could break.
        if (model.ResourceType != current.ResourceType)
        {
            ModelState.AddModelError(nameof(model.ResourceType), "The resource type can't be changed. Add a new resource of the other type instead.");
        }

        ValidateTypeSpecificFields(model);
        if (!ModelState.IsValid)
        {
            model.HasStoredSecret = !string.IsNullOrWhiteSpace(current.SecretCipherText);
            return View(model);
        }

        var resource = ToResource(model);
        resource.ResourceKey = current.ResourceKey;
        var updateSecret = model.ClearSecret || !string.IsNullOrWhiteSpace(model.SubscriptionKey);
        if (updateSecret)
        {
            resource.SecretCipherText = model.ClearSecret ? null : _secretProtector.Protect(model.SubscriptionKey);
            resource.SecretLastUpdatedUtc = model.ClearSecret ? null : DateTime.UtcNow;
        }

        await _resources.UpdateAsync(resource, updateSecret, cancellationToken);
        TempData["StatusMessage"] = "External resource saved.";
        return RedirectToAction(nameof(Edit), new { id });
    }

    private static bool UsesSecret(ExternalResourceType type) => type != ExternalResourceType.SharePointGraph;

    private static bool AllowsMultiple(ExternalResourceType type) => type == ExternalResourceType.SharePointGraph;

    /// <summary>Which fields matter depends on ResourceType, so [Required] alone can't express
    /// it — enforced here instead, mirroring the duplicate-type check already done inline.</summary>
    private void ValidateTypeSpecificFields(ExternalResourceFormViewModel model)
    {
        switch (model.ResourceType)
        {
            case ExternalResourceType.AzureSpeech:
                if (string.IsNullOrWhiteSpace(model.Region))
                {
                    ModelState.AddModelError(nameof(model.Region), "Azure region is required.");
                }
                if (string.IsNullOrWhiteSpace(model.Language))
                {
                    ModelState.AddModelError(nameof(model.Language), "Recognition language is required.");
                }
                break;

            case ExternalResourceType.CallDataApi:
                if (string.IsNullOrWhiteSpace(model.BaseUrl) || !Uri.TryCreate(model.BaseUrl, UriKind.Absolute, out _))
                {
                    ModelState.AddModelError(nameof(model.BaseUrl), "A valid absolute base URL is required — include the scheme, e.g. https://calldata.example.com.");
                }
                break;

            case ExternalResourceType.AzureDocumentIntelligence:
            case ExternalResourceType.AzureOpenAiEmbeddings:
            case ExternalResourceType.AzureAiSearch:
                if (string.IsNullOrWhiteSpace(model.Endpoint)
                    || !Uri.TryCreate(model.Endpoint, UriKind.Absolute, out var endpoint)
                    || endpoint.Scheme != Uri.UriSchemeHttps)
                {
                    ModelState.AddModelError(nameof(model.Endpoint), "A valid https endpoint URL is required, as shown on the resource's Keys and Endpoint page.");
                }
                if (model.ResourceType == ExternalResourceType.AzureOpenAiEmbeddings && string.IsNullOrWhiteSpace(model.EmbeddingDeployment))
                {
                    ModelState.AddModelError(nameof(model.EmbeddingDeployment), "The embedding deployment name is required.");
                }
                if (model.ResourceType == ExternalResourceType.AzureOpenAiEmbeddings && model.EmbeddingDimensions is null)
                {
                    ModelState.AddModelError(nameof(model.EmbeddingDimensions), "Embedding dimensions are required.");
                }
                if (model.ResourceType == ExternalResourceType.AzureAiSearch
                    && (string.IsNullOrWhiteSpace(model.SearchIndexName) || !System.Text.RegularExpressions.Regex.IsMatch(model.SearchIndexName.Trim(), "^[a-z0-9][a-z0-9-]{1,127}$")))
                {
                    ModelState.AddModelError(nameof(model.SearchIndexName), "An index name of lower-case letters, digits and hyphens is required.");
                }
                break;

            case ExternalResourceType.SharePointGraph:
                if (!Guid.TryParse(model.GraphTenantId, out _))
                {
                    ModelState.AddModelError(nameof(model.GraphTenantId), "The directory (tenant) ID must be a GUID.");
                }
                if (!Guid.TryParse(model.GraphClientId, out _))
                {
                    ModelState.AddModelError(nameof(model.GraphClientId), "The application (client) ID must be a GUID.");
                }
                if (string.IsNullOrWhiteSpace(model.CertificateThumbprint)
                    || !System.Text.RegularExpressions.Regex.IsMatch(model.CertificateThumbprint.Replace(" ", string.Empty), "^[0-9A-Fa-f]{40}$"))
                {
                    ModelState.AddModelError(nameof(model.CertificateThumbprint), "The certificate thumbprint is 40 hexadecimal characters.");
                }
                break;
        }
    }

    private static ExternalResource ToResource(ExternalResourceFormViewModel model)
    {
        var configJson = model.ResourceType switch
        {
            ExternalResourceType.CallDataApi => JsonSerializer.Serialize(new { baseUrl = model.BaseUrl!.Trim() }),
            ExternalResourceType.AzureDocumentIntelligence => JsonSerializer.Serialize(new { endpoint = model.Endpoint!.Trim() }),
            ExternalResourceType.AzureOpenAiEmbeddings => JsonSerializer.Serialize(new
            {
                endpoint = model.Endpoint!.Trim(),
                deployment = model.EmbeddingDeployment!.Trim(),
                dimensions = model.EmbeddingDimensions!.Value
            }),
            ExternalResourceType.AzureAiSearch => JsonSerializer.Serialize(new { endpoint = model.Endpoint!.Trim(), indexName = model.SearchIndexName!.Trim() }),
            ExternalResourceType.SharePointGraph => JsonSerializer.Serialize(new
            {
                tenantId = model.GraphTenantId!.Trim(),
                clientId = model.GraphClientId!.Trim(),
                certificateThumbprint = model.CertificateThumbprint!.Replace(" ", string.Empty).ToUpperInvariant()
            }),
            // Non-null by this point -- ValidateTypeSpecificFields already rejected a blank
            // Region/Language for this branch and returned before ToResource is ever called.
            _ => JsonSerializer.Serialize(new { region = model.Region!.Trim(), language = model.Language!.Trim() })
        };

        return new ExternalResource
        {
            Id = model.Id,
            ResourceType = model.ResourceType,
            DisplayName = model.DisplayName,
            Notes = model.Notes,
            ConfigJson = configJson,
            IsEnabled = model.IsEnabled
        };
    }

    private static ExternalResourceFormViewModel ToForm(ExternalResource resource)
    {
        var model = new ExternalResourceFormViewModel
        {
            Id = resource.Id,
            ResourceType = resource.ResourceType,
            DisplayName = resource.DisplayName,
            Notes = resource.Notes,
            Language = "en-US",
            IsEnabled = resource.IsEnabled,
            HasStoredSecret = !string.IsNullOrWhiteSpace(resource.SecretCipherText)
        };

        if (string.IsNullOrWhiteSpace(resource.ConfigJson))
        {
            return model;
        }

        try
        {
            using var doc = JsonDocument.Parse(resource.ConfigJson);
            if (doc.RootElement.TryGetProperty("region", out var regionEl))
            {
                model.Region = regionEl.GetString() ?? string.Empty;
            }
            if (doc.RootElement.TryGetProperty("language", out var languageEl))
            {
                model.Language = languageEl.GetString() ?? "en-US";
            }
            if (doc.RootElement.TryGetProperty("baseUrl", out var baseUrlEl))
            {
                model.BaseUrl = baseUrlEl.GetString();
            }
            if (doc.RootElement.TryGetProperty("endpoint", out var endpointEl))
            {
                model.Endpoint = endpointEl.GetString();
            }
            if (doc.RootElement.TryGetProperty("deployment", out var deploymentEl))
            {
                model.EmbeddingDeployment = deploymentEl.GetString();
            }
            if (doc.RootElement.TryGetProperty("dimensions", out var dimensionsEl) && dimensionsEl.TryGetInt32(out var dimensions))
            {
                model.EmbeddingDimensions = dimensions;
            }
            if (doc.RootElement.TryGetProperty("indexName", out var indexNameEl))
            {
                model.SearchIndexName = indexNameEl.GetString();
            }
            if (doc.RootElement.TryGetProperty("tenantId", out var tenantEl))
            {
                model.GraphTenantId = tenantEl.GetString();
            }
            if (doc.RootElement.TryGetProperty("clientId", out var clientEl))
            {
                model.GraphClientId = clientEl.GetString();
            }
            if (doc.RootElement.TryGetProperty("certificateThumbprint", out var thumbprintEl))
            {
                model.CertificateThumbprint = thumbprintEl.GetString();
            }
        }
        catch (JsonException)
        {
            // Leave defaults — a hand-edited/corrupt ConfigJson shouldn't crash the edit page.
        }

        return model;
    }
}
