using AIToolbox.Web.ArPayments;
using System.Security.Claims;
using AIToolbox.Web.Authorization;
using AIToolbox.Web.Configuration;
using AIToolbox.Web.Controllers;
using AIToolbox.Web.Data;
using AIToolbox.Web.Docs;
using AIToolbox.Web.Ductwork;
using AIToolbox.Web.Hubs;
using AIToolbox.Web.Security;
using AIToolbox.Web.Services;
using AIToolbox.Web.Services.CallEntityExtraction;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using System.Threading.RateLimiting;
using Serilog;
using Serilog.Events;
using Serilog.Filters;

var builder = WebApplication.CreateBuilder(args);

var diagnosticLogLevel = ConfigureSerilog(builder);
builder.Services.AddSingleton(sp =>
{
    diagnosticLogLevel.SetLogger(sp.GetRequiredService<ILogger<DiagnosticLogLevel>>());
    return diagnosticLogLevel;
});

builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection("Database"));
builder.Services.Configure<AIToolsDataProtectionOptions>(builder.Configuration.GetSection("DataProtection"));
builder.Services.Configure<AIToolsLoggingOptions>(builder.Configuration.GetSection("AIToolsLogging"));
builder.Services.Configure<MicrosoftEntraOptions>(builder.Configuration.GetSection("MicrosoftEntra"));
builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection("Storage"));
builder.Services.Configure<CorsOptions>(builder.Configuration.GetSection("Cors"));
builder.Services.Configure<SessionTokenValidationOptions>(builder.Configuration.GetSection("SessionTokenValidation"));
builder.Services.Configure<EmbedOptions>(builder.Configuration.GetSection("Embed"));
builder.Services.Configure<FfmpegOptions>(builder.Configuration.GetSection("Ffmpeg"));
builder.Services.Configure<SpeechAudioStorageOptions>(builder.Configuration.GetSection("SpeechAudioStorage"));

var dataProtectionOptions = builder.Configuration.GetSection("DataProtection").Get<AIToolsDataProtectionOptions>()
    ?? new AIToolsDataProtectionOptions();
var dataProtectionBuilder = builder.Services
    .AddDataProtection()
    .SetApplicationName(dataProtectionOptions.ApplicationName);

if (!string.IsNullOrWhiteSpace(dataProtectionOptions.KeysPath))
{
    var keysPath = Environment.ExpandEnvironmentVariables(dataProtectionOptions.KeysPath.Trim());
    Directory.CreateDirectory(keysPath);
    dataProtectionBuilder.PersistKeysToFileSystem(new DirectoryInfo(keysPath));
}

builder.Services.AddDuctwork(builder.Configuration);
builder.Services.AddDocs(builder.Configuration);
builder.Services.AddArPayments();
builder.Services.AddScoped<AIToolbox.Web.SchemaAdmin.SchemaStatusService>();

builder.Services.AddHttpClient("AiProviders", client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("AIToolbox/1.0");
    client.Timeout = Timeout.InfiniteTimeSpan;
});

builder.Services.AddHttpClient("AzureSpeech", client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("AIToolbox/1.0");
    client.Timeout = TimeSpan.FromSeconds(35);
});

builder.Services.AddHttpClient("McpClient", client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("AIToolbox/1.0");
    client.Timeout = TimeSpan.FromSeconds(30);
});

builder.Services.AddHttpClient("CallDataApi", client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("AIToolbox/1.0");
    client.Timeout = TimeSpan.FromSeconds(10);
});

// Singleton, not Scoped: it only reads a connection string once and hands out a fresh
// SqlConnection per call (opened/disposed inline by each repository method) -- no per-request
// state at all. Needs to be Singleton because IMcpClientCredentialRepository below (which wraps
// it) is a dependency of UiCapabilityProvider, itself Singleton for its manifest cache to
// actually survive across requests -- a Scoped dependency there would be a captive-dependency
// violation (throws under DI scope validation, e.g. in Development).
builder.Services.AddSingleton<SqlConnectionFactory>();
builder.Services.AddScoped<DatabaseInitializer>();
builder.Services.AddScoped<IAiProviderRepository, AiProviderRepository>();
builder.Services.AddScoped<IExternalResourceRepository, ExternalResourceRepository>();
builder.Services.AddScoped<IAuthorizedUserRepository, AuthorizedUserRepository>();
builder.Services.AddScoped<IEventLogRepository, EventLogRepository>();
builder.Services.AddScoped<IPromptRunRepository, PromptRunRepository>();
builder.Services.AddScoped<IPlatformRepository, PlatformRepository>();
builder.Services.AddScoped<IApiConsumerRepository, ApiConsumerRepository>();
// Singleton for the same reason as SqlConnectionFactory above -- stateless (opens/disposes its
// own connection per call), and UiCapabilityProvider (Singleton) depends on it directly.
builder.Services.AddSingleton<IMcpClientCredentialRepository, McpClientCredentialRepository>();
builder.Services.AddSingleton<IMcpAccessTokenProvider, McpAccessTokenProvider>();
builder.Services.AddSingleton<IJwksCache, JwksCache>();
builder.Services.AddSingleton<ISessionTokenValidator, SessionTokenValidator>();
builder.Services.AddSingleton<IEmbedOriginResolver, EmbedOriginResolver>();
builder.Services.AddScoped<IP21McpClientFactory, P21McpClientFactory>();
builder.Services.AddScoped<IAiChatClientFactory, AiChatClientFactory>();
builder.Services.AddSingleton<IUiCapabilityProvider, UiCapabilityProvider>();
builder.Services.AddScoped<IConversationRepository, ConversationRepository>();
builder.Services.AddScoped<IRetentionSettingsRepository, RetentionSettingsRepository>();
builder.Services.AddScoped<IConversationUsageRollupRepository, ConversationUsageRollupRepository>();
builder.Services.AddHostedService<ConversationRetentionPurgeService>();
builder.Services.AddScoped<IPicSearchChatService, PicSearchChatService>();
builder.Services.AddScoped<IAiBatchRepository, AiBatchRepository>();
builder.Services.AddScoped<ISecretProtector, DataProtectionSecretProtector>();
builder.Services.AddScoped<IApiKeyService, ApiKeyService>();
builder.Services.AddScoped<IAccessControlService, AccessControlService>();
builder.Services.AddScoped<IExternalUserClaimsEnricher, ExternalUserClaimsEnricher>();
builder.Services.AddScoped<IAiProviderClient, AiProviderClient>();
builder.Services.AddScoped<ISpeechTranscriptionService, SpeechTranscriptionService>();
builder.Services.AddScoped<ISpeechAudioTranscoder, FfmpegSpeechAudioTranscoder>();
builder.Services.AddScoped<ISpeechAudioArchiveService, SpeechAudioArchiveService>();
builder.Services.AddScoped<IPromptOrchestrator, PromptOrchestrator>();
builder.Services.AddScoped<IFileStorageService, FileStorageService>();
builder.Services.AddScoped<IProductParsingService, ProductParsingService>();
builder.Services.AddScoped<IAiBatchProviderClient, AiBatchProviderClient>();
builder.Services.AddScoped<IAiBatchService, AiBatchService>();
builder.Services.AddSingleton<IProductParsingJobQueue, ProductParsingJobQueue>();
builder.Services.AddHostedService<ProductParsingBackgroundService>();
builder.Services.AddHostedService<AiBatchPollingService>();
builder.Services.AddHostedService<SpeechAudioRetentionPurgeService>();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<ICallTranscriptWindowStore, CallTranscriptWindowStore>();
builder.Services.AddSingleton<ICallEntityExtractionQueue, CallEntityExtractionQueue>();
builder.Services.AddSingleton<IIdentifierCandidateExtractor, RegexIdentifierCandidateExtractor>();
builder.Services.AddSingleton<P21ValidationCircuitBreaker>();
builder.Services.AddScoped<IP21IdentifierValidationClient, P21IdentifierValidationClient>();
builder.Services.AddSingleton<IEntityActionCatalog, StaticEntityActionCatalog>();
builder.Services.AddScoped<ICallEventNotifier, CallDataApiNotifier>();
builder.Services.AddScoped<CallDataApiAdminClient>();
builder.Services.AddSignalR();
builder.Services.AddSingleton<ICallActivityBroadcaster, CallActivityBroadcaster>();
builder.Services.AddHostedService<CallEntityExtractionBackgroundService>();
builder.Services.AddHostedService<CallTranscriptWindowIdleCleanupService>();
builder.Services.AddSingleton<IMarkdownRenderer, MarkdownRenderer>();
builder.Services.AddScoped<IAuthorizationHandler, ActiveUserAuthorizationHandler>();
builder.Services.AddScoped<IAuthorizationHandler, AdminUserAuthorizationHandler>();
builder.Services.AddScoped<IAuthorizationHandler, ToolAccessAuthorizationHandler>();

builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = "AIToolsSmart";
        options.DefaultChallengeScheme = "AIToolsSmart";
    })
    .AddPolicyScheme("AIToolsSmart", "AITools cookie or bearer", options =>
    {
        options.ForwardDefaultSelector = context =>
        {
            var authorization = context.Request.Headers.Authorization.ToString();
            if (context.Request.Headers.ContainsKey("X-AIToolbox-Api-Key")
                || authorization.StartsWith("Bearer aitb_", StringComparison.OrdinalIgnoreCase))
            {
                return ApiKeyAuthenticationHandler.SchemeName;
            }

            return context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
                    ? JwtBearerDefaults.AuthenticationScheme
                    : CookieAuthenticationDefaults.AuthenticationScheme;
        };
    })
    .AddCookie(options =>
    {
        options.Cookie.Name = ".AIToolsCompare.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.AccessDeniedPath = "/Account/AccessDenied";
        options.LoginPath = "/Account/SignIn";
        options.SlidingExpiration = true;
    })
    .AddOpenIdConnect(options =>
    {
        var entra = builder.Configuration.GetSection("MicrosoftEntra").Get<MicrosoftEntraOptions>()
            ?? new MicrosoftEntraOptions();
        options.Authority = $"{entra.Instance.TrimEnd('/')}/{entra.TenantId}/v2.0";
        options.ClientId = entra.ClientId;
        options.ClientSecret = entra.ClientSecret;
        options.CallbackPath = entra.CallbackPath;
        options.ResponseType = OpenIdConnectResponseType.Code;
        options.SaveTokens = false;
        options.GetClaimsFromUserInfoEndpoint = true;
        options.Scope.Add("email");
        options.Scope.Add("profile");
        options.TokenValidationParameters = new TokenValidationParameters
        {
            NameClaimType = "name",
            RoleClaimType = ClaimTypes.Role,
            ValidateIssuer = false
        };
        options.Events = new OpenIdConnectEvents
        {
            OnTokenValidated = async context =>
            {
                var principal = context.Principal;
                if (principal?.Identity is not ClaimsIdentity)
                {
                    context.Fail("The signed-in user was not available.");
                    return;
                }

                var email = principal.GetEmailAddress();
                if (string.IsNullOrWhiteSpace(email))
                {
                    context.Fail("The signed-in user did not provide an email claim.");
                    return;
                }

                var enricher = context.HttpContext.RequestServices.GetRequiredService<IExternalUserClaimsEnricher>();
                await enricher.EnrichAsync(
                    principal,
                    context.HttpContext,
                    recordLogin: true,
                    cancellationToken: context.HttpContext.RequestAborted);
            },
            OnRemoteFailure = context =>
            {
                context.HandleResponse();
                if (IsAdminConsentCallback(context.Request, context.Failure))
                {
                    context.Response.Redirect(BuildAdminConsentCompleteUrl(context.Request));
                    return Task.CompletedTask;
                }

                var message = Uri.EscapeDataString(context.Failure?.Message ?? "Microsoft sign-in failed.");
                context.Response.Redirect($"{context.Request.PathBase}/Account/ExternalAuthFailed?message={message}");
                return Task.CompletedTask;
            }
        };
    })
    .AddJwtBearer(options =>
    {
        var entra = builder.Configuration.GetSection("MicrosoftEntra").Get<MicrosoftEntraOptions>()
            ?? new MicrosoftEntraOptions();
        options.Authority = $"{entra.Instance.TrimEnd('/')}/{entra.TenantId}/v2.0";
        options.Audience = string.IsNullOrWhiteSpace(entra.ApiAudience)
            ? entra.ClientId
            : entra.ApiAudience;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            NameClaimType = "name",
            RoleClaimType = ClaimTypes.Role,
            ValidateIssuer = false
        };
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = async context =>
            {
                if (context.Principal is null)
                {
                    context.Fail("The bearer token principal was not available.");
                    return;
                }

                var enricher = context.HttpContext.RequestServices.GetRequiredService<IExternalUserClaimsEnricher>();
                await enricher.EnrichAsync(
                    context.Principal,
                    context.HttpContext,
                    cancellationToken: context.HttpContext.RequestAborted);
            }
        };
    })
    .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
        ApiKeyAuthenticationHandler.SchemeName,
        _ => { });

builder.Services.AddCors(options =>
{
    options.AddPolicy("ChromeExtensionApi", policy =>
    {
        var origins = builder.Configuration
            .GetSection("Cors:ChromeExtensionOrigins")
            .Get<string[]>() ?? [];
        if (origins.Length > 0)
        {
            policy.WithOrigins(origins)
                .AllowAnyHeader()
                .AllowAnyMethod();
        }
    });

    // Explicit allowlist only, never a wildcard (Part 4.2) — this tenant's own P21 Toolbox
    // origin, e.g. "https://app.p21toolbox.com".
    options.AddPolicy("PicSearchChat", policy =>
    {
        var origins = builder.Configuration
            .GetSection("Cors:PicSearchOrigins")
            .Get<string[]>() ?? [];
        if (origins.Length > 0)
        {
            policy.WithOrigins(origins)
                .WithHeaders("Content-Type", "X-P21-Session-Token")
                .WithMethods("POST");
        }
    });
});

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("ActiveUser", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new ActiveUserRequirement());
    });

    options.AddPolicy("AdminOnly", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new ActiveUserRequirement(), new AdminUserRequirement());
    });

    options.AddPolicy("Tool:ProductParser", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new ToolAccessRequirement(ProductParsingService.ToolKey));
    });

    options.AddPolicy("ApiConsumer", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireRole("ApiConsumer");
    });

    options.AddDuctworkPolicies();

    options.AddPolicy("BatchApiAccess", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(context =>
            context.User.IsInRole("Admin")
            || !context.User.IsApiConsumer()
            || context.User.HasApiScope(KnownApiScopes.BatchRead)
            || context.User.HasApiScope(KnownApiScopes.BatchWrite));
    });
});

builder.Services.AddControllersWithViews(options =>
{
    options.Filters.Add(new AuthorizeFilter("ActiveUser"));
});

// The picsearch chat endpoint is [AllowAnonymous] against the global filter above (see its own
// doc comment) — it is now the only unauthenticated, AI-provider-spending endpoint in the app,
// so it gets its own per-IP rate limit rather than relying on any authenticated-user throttle.
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy(PicSearchChatController.RateLimiterPolicyName, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                Window = TimeSpan.FromMinutes(1),
                PermitLimit = 10,
                QueueLimit = 0
            }));

    // A bit more permissive than picsearch-chat's 10/min — starting/stopping a recording a few
    // times while composing one question is normal use, not abuse.
    options.AddPolicy(PicSearchChatController.SpeechRateLimiterPolicyName, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                Window = TimeSpan.FromMinutes(1),
                PermitLimit = 20,
                QueueLimit = 0
            }));
});

var app = builder.Build();

var sessionTokenOptions = app.Services.GetRequiredService<IOptions<SessionTokenValidationOptions>>().Value;
Log.Information(
    "Session token validation configured: ExpectedIssuer={ExpectedIssuer}; ExpectedAudience={ExpectedAudience}; JwksUrl={JwksUrl}. " +
    "A mismatched ExpectedAudience against this tenant's dbo.tenant.ai_toolbox_origin_url on the P21 Toolbox side causes every session token to silently degrade to anonymous tier.",
    sessionTokenOptions.ExpectedIssuer,
    sessionTokenOptions.ExpectedAudience,
    sessionTokenOptions.JwksUrl);

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseRouting();
app.UseMiddleware<FrameGuardMiddleware>();

app.UseSerilogRequestLogging(options =>
{
    options.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000} ms";
    options.GetLevel = (httpContext, elapsed, ex) =>
        ex is not null || httpContext.Response.StatusCode >= 500
            ? LogEventLevel.Error
            : httpContext.Response.StatusCode >= 400
                ? LogEventLevel.Warning
                : IsRoutinePollingPath(httpContext.Request.Path)
                    ? LogEventLevel.Verbose
                    : LogEventLevel.Information;
    options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
    {
        diagnosticContext.Set("UserEmail", httpContext.User.GetEmailAddress() ?? httpContext.User.Identity?.Name);
        diagnosticContext.Set("RemoteIpAddress", httpContext.Connection.RemoteIpAddress?.ToString());
        diagnosticContext.Set("UserAgent", httpContext.Request.Headers.UserAgent.ToString());
        var path = httpContext.Request.Path;
        if (path.StartsWithSegments("/ProductParser", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/PdfProductParser", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/api/v1/product-parse", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/api/v1/pdf-parse", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/api/v1/products", StringComparison.OrdinalIgnoreCase))
        {
            diagnosticContext.Set("ToolKey", ProductParsingService.ToolKey);
        }
        else if (path.StartsWithSegments("/Compare", StringComparison.OrdinalIgnoreCase))
        {
            diagnosticContext.Set("ToolKey", "AICompare");
        }
        else if (path.StartsWithSegments("/DocsChat", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/api/docs", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/embed/docs-chat", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/Admin/Docs", StringComparison.OrdinalIgnoreCase))
        {
            diagnosticContext.Set("ToolKey", DocsTool.ToolKey);
        }
    };
});

app.UseCors("ChromeExtensionApi");
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapStaticAssets();
app.MapControllers();
app.MapHub<CallMonitorHub>("/hubs/call-monitor");
app.MapHub<DuctworkProgressHub>(DuctworkProgressHub.Path);

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();

await InitializeDatabaseAsync(app);

app.Run();

// Endpoints hit on a timer by background workers and open admin pages. A successful (or redirected)
// call to one of these is not worth a log line: together they were ~95% of the site log. They are
// logged at Verbose, which not even the Debug window shows; failures (>= 400) are still logged
// normally by the GetLevel rule above.
static bool IsRoutinePollingPath(PathString path) =>
    path.StartsWithSegments("/api/v1/ductwork/worker", StringComparison.OrdinalIgnoreCase)
    || path.StartsWithSegments("/api/v1/call-pipeline/status", StringComparison.OrdinalIgnoreCase)
    || path.StartsWithSegments("/Jobs/InProgress", StringComparison.OrdinalIgnoreCase);

static DiagnosticLogLevel ConfigureSerilog(WebApplicationBuilder builder)
{
    var diagnosticLogLevel = new DiagnosticLogLevel();

    var options = builder.Configuration.GetSection("AIToolsLogging").Get<AIToolsLoggingOptions>()
        ?? new AIToolsLoggingOptions();
    var basePath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(options.BasePath.Trim()));
    Directory.CreateDirectory(basePath);

    const string outputTemplate = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{SourceContext}] [{ToolKey}] [{UserEmail}] {Message:lj}{NewLine}{Exception}";
    const string docsOutputTemplate = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{SourceContext}] [{KbKey}] [{CorrelationId}] [{UserEmail}] {Message:lj}{NewLine}{Exception}";

    builder.Host.UseSerilog((context, services, loggerConfiguration) =>
    {
        loggerConfiguration
            // Information normally; an admin can raise it to Debug for a bounded window
            // (Admin > Diagnostic Logging). The overrides below still apply on top of it.
            .MinimumLevel.ControlledBy(diagnosticLogLevel.Switch)
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.AspNetCore.Authentication", LogEventLevel.Information)
            .MinimumLevel.Override("Microsoft.AspNetCore.Authorization", LogEventLevel.Information)
            .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
            // The authorization/cookie/OIDC challenge lines for an anonymous poll of /Jobs/InProgress
            // (a stale admin tab left open after its session expired) are the same routine noise as
            // the request line itself. RequestPath comes from ASP.NET's own request logging scope; if
            // it were ever absent this filter simply would not match and nothing would be hidden.
            .Filter.ByExcluding(logEvent =>
                !diagnosticLogLevel.IsElevated
                && logEvent.Level == LogEventLevel.Information
                && logEvent.Properties.TryGetValue("SourceContext", out var source)
                && source is ScalarValue { Value: string sourceContext }
                && sourceContext.StartsWith("Microsoft.AspNetCore.Auth", StringComparison.Ordinal)
                && logEvent.Properties.TryGetValue("RequestPath", out var requestPath)
                && requestPath is ScalarValue { Value: string requestPathText }
                && requestPathText.StartsWith("/Jobs/InProgress", StringComparison.OrdinalIgnoreCase))
            .Enrich.FromLogContext()
            .Enrich.WithProperty("Application", "AIToolbox")
            .Enrich.WithProperty("Environment", context.HostingEnvironment.EnvironmentName)
            .ReadFrom.Services(services)
            .WriteTo.File(
                Path.Combine(basePath, "app", "aitoolbox-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: options.RetainedFileCountLimit,
                fileSizeLimitBytes: options.FileSizeLimitBytes,
                rollOnFileSizeLimit: true,
                shared: true,
                outputTemplate: outputTemplate)
            .WriteTo.Logger(lc => lc
                .Filter.ByIncludingOnly(logEvent => logEvent.Level >= LogEventLevel.Error)
                .WriteTo.File(
                    Path.Combine(basePath, "exceptions", "site-exceptions-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: options.RetainedFileCountLimit,
                    fileSizeLimitBytes: options.FileSizeLimitBytes,
                    rollOnFileSizeLimit: true,
                    shared: true,
                    outputTemplate: outputTemplate))
            .WriteTo.Logger(lc => lc
                .Filter.ByIncludingOnly(Matching.WithProperty<string>("ToolKey", value =>
                    string.Equals(value, "AICompare", StringComparison.OrdinalIgnoreCase)))
                .WriteTo.File(
                    Path.Combine(basePath, "AICompare", "aicompare-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: options.RetainedFileCountLimit,
                    fileSizeLimitBytes: options.FileSizeLimitBytes,
                    rollOnFileSizeLimit: true,
                    shared: true,
                    outputTemplate: outputTemplate))
            .WriteTo.Logger(lc => lc
                .Filter.ByIncludingOnly(Matching.WithProperty<string>("ToolKey", value =>
                    string.Equals(value, ProductParsingService.ToolKey, StringComparison.OrdinalIgnoreCase)))
                .WriteTo.File(
                    Path.Combine(basePath, ProductParsingService.ToolKey, "product-parser-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: options.RetainedFileCountLimit,
                    fileSizeLimitBytes: options.FileSizeLimitBytes,
                    rollOnFileSizeLimit: true,
                    shared: true,
                    outputTemplate: outputTemplate))
            // Document Q&A: chat turns and sync runs. Lines carry {KbKey} and {CorrelationId} (the turn id shown to the user),
            // so a reported answer can be found here and in the admin trace viewer. Question text is not written here; it is
            // kept only in the docs trace tables, under their retention period.
            .WriteTo.Logger(lc => lc
                .Filter.ByIncludingOnly(Matching.WithProperty<string>("ToolKey", value =>
                    string.Equals(value, DocsTool.ToolKey, StringComparison.OrdinalIgnoreCase)))
                .WriteTo.File(
                    Path.Combine(basePath, DocsTool.ToolKey, "docs-chat-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: options.RetainedFileCountLimit,
                    fileSizeLimitBytes: options.FileSizeLimitBytes,
                    rollOnFileSizeLimit: true,
                    shared: true,
                    outputTemplate: docsOutputTemplate));
    });

    return diagnosticLogLevel;
}

static async Task InitializeDatabaseAsync(WebApplication app)
{
    var options = app.Configuration.GetSection("Database").Get<DatabaseOptions>() ?? new DatabaseOptions();
    if (!options.InitializeOnStartup)
    {
        return;
    }

    try
    {
        await using var scope = app.Services.CreateAsyncScope();
        var initializer = scope.ServiceProvider.GetRequiredService<DatabaseInitializer>();
        await initializer.InitializeAsync();
    }
    catch (Exception ex)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("DatabaseInitialization");
        logger.LogError(ex, "Database initialization failed.");

        if (!app.Environment.IsDevelopment())
        {
            throw;
        }
    }
}

static bool IsAdminConsentCallback(HttpRequest request, Exception? failure)
{
    if (request.Query.ContainsKey("admin_consent"))
    {
        return true;
    }

    return request.Query.ContainsKey("tenant")
        && failure?.Message.Contains("State is null or empty", StringComparison.OrdinalIgnoreCase) == true;
}

static string BuildAdminConsentCompleteUrl(HttpRequest request)
{
    var redirect = $"{request.PathBase}/Account/AdminConsentComplete";
    var separator = "?";
    foreach (var key in new[] { "admin_consent", "tenant", "error", "error_description" })
    {
        if (!request.Query.TryGetValue(key, out var values) || values.Count == 0)
        {
            continue;
        }

        redirect += separator
            + Uri.EscapeDataString(key)
            + "="
            + Uri.EscapeDataString(values.ToString());
        separator = "&";
    }

    return redirect;
}
