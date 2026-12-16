using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;

namespace AIToolbox.Web.Docs;

/// <summary>A Microsoft Graph call failed. <see cref="RequestId"/> is Graph's request-id, for matching against Microsoft's logs.</summary>
public sealed class GraphRequestException(string message, int? httpStatus, string? requestId, Exception? inner = null)
    : Exception(message, inner)
{
    public int? HttpStatus { get; } = httpStatus;
    public string? RequestId { get; } = requestId;
}

/// <summary>Graph no longer accepts the saved delta link (HTTP 410); the library must be enumerated from the start.</summary>
public sealed class DeltaExpiredException(string? requestId) : Exception("The SharePoint change token has expired; a full re-sync is needed.")
{
    public string? RequestId { get; } = requestId;
}

public sealed record DriveLocation(string SiteId, string DriveId, string FolderItemId);

/// <summary>One changed item from a delta query. Graph's delta does not report paths in SharePoint, only the parent's id.</summary>
public sealed record DriveDeltaItem(
    string Id,
    string? Name,
    string? ParentId,
    bool IsFolder,
    bool IsFile,
    bool IsDeleted,
    string? ContentTag,
    long? Size,
    string? WebUrl,
    DateTime? LastModifiedUtc);

public sealed record DriveDelta(IReadOnlyList<DriveDeltaItem> Items, string DeltaLink, int PageCount);

/// <summary>
/// Reads SharePoint document libraries through Microsoft Graph as the Document Q&amp;A app (application permission
/// Sites.Selected), signing in with a certificate from the server's certificate store. Throttling (429/503) is retried
/// after the Retry-After Graph sends. Every failure carries Graph's request-id.
/// </summary>
public sealed class GraphDriveClient(IHttpClientFactory httpClientFactory, ILogger<GraphDriveClient> logger)
{
    public const string HttpClientName = "DocsGraph";
    private const string GraphBase = "https://graph.microsoft.com/v1.0";
    private static readonly string[] Scopes = ["https://graph.microsoft.com/.default"];
    private const int MaxAttempts = 6;

    // One credential per app identity, kept so its token cache survives between calls.
    private readonly ConcurrentDictionary<string, TokenCredential> _credentials = new(StringComparer.OrdinalIgnoreCase);

    public async Task<DriveLocation> ResolveAsync(GraphAppSettings app, string siteUrl, string libraryName, string folderPath, CancellationToken ct)
    {
        if (!Uri.TryCreate(siteUrl, UriKind.Absolute, out var site))
            throw new GraphRequestException($"'{siteUrl}' is not a valid site URL.", null, null);

        var siteJson = await GetJsonAsync(app, $"{GraphBase}/sites/{site.Host}:{site.AbsolutePath.TrimEnd('/')}?$select=id,webUrl", ct);
        var siteId = siteJson.GetProperty("id").GetString()!;

        var drivesJson = await GetJsonAsync(app, $"{GraphBase}/sites/{siteId}/drives?$select=id,name,webUrl", ct);
        string? driveId = null;
        var names = new List<string>();
        foreach (var drive in drivesJson.GetProperty("value").EnumerateArray())
        {
            var name = drive.GetProperty("name").GetString() ?? string.Empty;
            var webUrl = drive.TryGetProperty("webUrl", out var w) ? w.GetString() ?? string.Empty : string.Empty;
            names.Add(name);
            // The default library is named "Documents" in Graph but "Shared Documents" in its URL; accept either.
            var urlName = Uri.UnescapeDataString(webUrl.TrimEnd('/').Split('/').LastOrDefault() ?? string.Empty);
            if (string.Equals(name, libraryName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(urlName, libraryName, StringComparison.OrdinalIgnoreCase))
            {
                driveId = drive.GetProperty("id").GetString();
                break;
            }
        }

        if (driveId is null)
            throw new GraphRequestException($"No document library named '{libraryName}' on {siteUrl}. Libraries the app can see: {string.Join(", ", names)}.", null, null);

        var folder = folderPath.Trim('/');
        var folderUrl = folder.Length == 0
            ? $"{GraphBase}/drives/{driveId}/root?$select=id"
            : $"{GraphBase}/drives/{driveId}/root:/{string.Join('/', folder.Split('/').Select(Uri.EscapeDataString))}?$select=id,folder";
        var folderJson = await GetJsonAsync(app, folderUrl, ct);
        if (folder.Length > 0 && !folderJson.TryGetProperty("folder", out _))
            throw new GraphRequestException($"'{folderPath}' in '{libraryName}' is a file, not a folder.", null, null);

        return new DriveLocation(siteId, driveId, folderJson.GetProperty("id").GetString()!);
    }

    /// <summary>
    /// Every change since <paramref name="deltaLink"/>, or every item in the library when it is null. SharePoint supports delta
    /// only from the library root, so the caller filters to its folder by parent id.
    /// </summary>
    public async Task<DriveDelta> GetDeltaAsync(GraphAppSettings app, string driveId, string? deltaLink, CancellationToken ct)
    {
        var url = deltaLink ?? $"{GraphBase}/drives/{driveId}/root/delta?$select=id,name,file,folder,deleted,parentReference,cTag,eTag,size,webUrl,lastModifiedDateTime";
        var items = new List<DriveDeltaItem>();
        var pages = 0;

        while (true)
        {
            JsonElement page;
            try
            {
                page = await GetJsonAsync(app, url, ct);
            }
            catch (GraphRequestException ex) when (ex.HttpStatus == (int)HttpStatusCode.Gone)
            {
                throw new DeltaExpiredException(ex.RequestId);
            }

            pages++;
            foreach (var item in page.GetProperty("value").EnumerateArray())
            {
                items.Add(new DriveDeltaItem(
                    item.GetProperty("id").GetString()!,
                    item.TryGetProperty("name", out var n) ? n.GetString() : null,
                    item.TryGetProperty("parentReference", out var p) && p.TryGetProperty("id", out var pid) ? pid.GetString() : null,
                    item.TryGetProperty("folder", out _) || item.TryGetProperty("root", out _),
                    item.TryGetProperty("file", out _),
                    item.TryGetProperty("deleted", out _),
                    // cTag changes when the content changes; eTag also changes on a rename. Content is what decides a re-index.
                    item.TryGetProperty("cTag", out var c) ? c.GetString() : item.TryGetProperty("eTag", out var e) ? e.GetString() : null,
                    item.TryGetProperty("size", out var s) && s.TryGetInt64(out var size) ? size : null,
                    item.TryGetProperty("webUrl", out var w) ? w.GetString() : null,
                    item.TryGetProperty("lastModifiedDateTime", out var m) && m.TryGetDateTime(out var modified) ? modified.ToUniversalTime() : null));
            }

            if (page.TryGetProperty("@odata.nextLink", out var next))
            {
                url = next.GetString()!;
                continue;
            }

            if (page.TryGetProperty("@odata.deltaLink", out var delta))
            {
                return new DriveDelta(items, delta.GetString()!, pages);
            }

            throw new GraphRequestException("Graph returned a delta page with neither a next link nor a delta link.", null, null);
        }
    }

    /// <summary>Downloads a file. Larger than <paramref name="maxBytes"/> fails rather than filling memory.</summary>
    public async Task<byte[]> DownloadAsync(GraphAppSettings app, string driveId, string itemId, long maxBytes, CancellationToken ct)
    {
        using var response = await SendAsync(app, $"{GraphBase}/drives/{driveId}/items/{itemId}/content", HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.Content.Headers.ContentLength is { } length && length > maxBytes)
            throw new GraphRequestException($"The file is {length:N0} bytes, over the {maxBytes:N0}-byte limit.", (int)response.StatusCode, RequestIdOf(response));

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new GraphRequestException($"The file is over the {maxBytes:N0}-byte limit.", (int)response.StatusCode, RequestIdOf(response));
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private async Task<JsonElement> GetJsonAsync(GraphAppSettings app, string url, CancellationToken ct)
    {
        using var response = await SendAsync(app, url, HttpCompletionOption.ResponseContentRead, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task<HttpResponseMessage> SendAsync(GraphAppSettings app, string url, HttpCompletionOption completion, CancellationToken ct)
    {
        var token = await GetTokenAsync(app, ct);
        var client = httpClientFactory.CreateClient(HttpClientName);

        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, completion, ct);
            }
            catch (HttpRequestException ex) when (attempt < MaxAttempts)
            {
                logger.LogWarning(ex, "Graph request failed to connect (attempt {Attempt}); retrying.", attempt);
                await Task.Delay(Backoff(attempt, null), ct);
                continue;
            }

            if (response.IsSuccessStatusCode) return response;

            var status = (int)response.StatusCode;
            var requestId = RequestIdOf(response);
            if (status is 429 or 503 or 504 && attempt < MaxAttempts)
            {
                var wait = Backoff(attempt, response.Headers.RetryAfter);
                logger.LogInformation("Graph throttled the request ({Status}, request-id {RequestId}); waiting {Wait}.", status, requestId, wait);
                response.Dispose();
                await Task.Delay(wait, ct);
                continue;
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            response.Dispose();
            throw new GraphRequestException(DescribeFailure(status, body), status, requestId);
        }
    }

    private static string DescribeFailure(int status, string body)
    {
        var detail = body.Length > 500 ? body[..500] : body;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var message))
                detail = message.GetString() ?? detail;
        }
        catch (JsonException)
        {
            // Not JSON; the raw excerpt is the best we have.
        }

        var hint = status switch
        {
            401 => " The app could not sign in: check the tenant id, client id and certificate.",
            403 => " The app is signed in but not allowed: check that it was granted read on this site (Sites.Selected).",
            404 => " Not found: check the site URL, library name and folder path.",
            _ => string.Empty
        };
        return $"Graph returned {status}: {detail}.{hint}";
    }

    private static TimeSpan Backoff(int attempt, RetryConditionHeaderValue? retryAfter)
    {
        if (retryAfter?.Delta is { } delta) return delta < TimeSpan.FromMinutes(5) ? delta : TimeSpan.FromMinutes(5);
        if (retryAfter?.Date is { } date) return Max(date - DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1));
        return TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, attempt)));
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static string? RequestIdOf(HttpResponseMessage response) =>
        response.Headers.TryGetValues("request-id", out var values) ? values.FirstOrDefault() : null;

    private async Task<string> GetTokenAsync(GraphAppSettings app, CancellationToken ct)
    {
        var credential = _credentials.GetOrAdd($"{app.TenantId}|{app.ClientId}|{app.CertificateThumbprint}", _ =>
            new ClientCertificateCredential(app.TenantId, app.ClientId, LoadCertificate(app.CertificateThumbprint)));
        try
        {
            var token = await credential.GetTokenAsync(new TokenRequestContext(Scopes), ct);
            return token.Token;
        }
        catch (AuthenticationFailedException ex)
        {
            throw new GraphRequestException($"The SharePoint app could not sign in: {ex.Message}", 401, null, ex);
        }
    }

    /// <summary>The certificate with its private key, from the machine store first, then the app pool user's store.</summary>
    public static X509Certificate2 LoadCertificate(string thumbprint)
    {
        foreach (var location in new[] { StoreLocation.LocalMachine, StoreLocation.CurrentUser })
        {
            using var store = new X509Store(StoreName.My, location);
            store.Open(OpenFlags.ReadOnly);
            var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
            foreach (var certificate in found)
            {
                if (certificate.HasPrivateKey) return certificate;
            }
        }

        throw new DocsNotConfiguredException(
            $"No certificate with thumbprint {thumbprint} and a usable private key in LocalMachine\\My or CurrentUser\\My. " +
            "Install it with its private key and give the app pool identity read access to the key.");
    }
}
