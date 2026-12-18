using AIToolbox.Ductwork.Core.Data;
using Microsoft.Extensions.Options;

namespace AIToolbox.Web.ArPayments;

public static class ArPaymentsTool
{
    /// <summary>The dbo.ToolDefinitions row whose allow list decides who may use the AR payment tool.</summary>
    public const string ToolKey = "ArPaymentImport";

    public const string Schema = "arpay";
}

public sealed class ArPaymentsOptions
{
    /// <summary>Applies the arpay schema migrations at startup. Off unless turned on, like Docs and Ductwork, so a deploy never changes the database by accident.</summary>
    public bool RunMigrationsOnStartup { get; set; }
}

public static class ArPaymentsServiceCollectionExtensions
{
    public static IServiceCollection AddArPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ArPaymentsOptions>(configuration.GetSection("ArPayments"));
        services.AddSingleton<ArPaymentRepository>();
        services.AddScoped<ArPaymentExtractionService>();
        services.AddHostedService<ArPaymentsMigrationService>();
        return services;
    }
}

/// <summary>Applies the arpay schema when ArPayments:RunMigrationsOnStartup is on.</summary>
public sealed class ArPaymentsMigrationService(IOptions<ArPaymentsOptions> options, IConfiguration configuration, ILogger<ArPaymentsMigrationService> logger) : IHostedService
{
    public static MigrationRunner CreateRunner() =>
        new(MigrationRunner.LoadEmbedded(typeof(ArPaymentsMigrationService).Assembly, "AIToolbox.Web.ArPayments.Migrations."), ArPaymentsTool.Schema);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.RunMigrationsOnStartup)
        {
            logger.LogInformation("AR payment migrations are not run at startup (ArPayments:RunMigrationsOnStartup is off).");
            return;
        }

        var connectionString = configuration.GetConnectionString("AITools")
            ?? throw new InvalidOperationException("Missing ConnectionStrings:AITools.");
        var result = await CreateRunner().MigrateAsync(connectionString, cancellationToken);
        logger.LogInformation("AR payment migrations applied: {Applied}; already applied: {Already}.",
            string.Join(", ", result.Applied), string.Join(", ", result.AlreadyApplied));
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
