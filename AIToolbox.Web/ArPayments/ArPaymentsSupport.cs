using AIToolbox.Ductwork.Core.Data;

namespace AIToolbox.Web.ArPayments;

public static class ArPaymentsTool
{
    /// <summary>The dbo.ToolDefinitions row whose allow list decides who may use the AR payment tool.</summary>
    public const string ToolKey = "ArPaymentImport";

    public const string Schema = "arpay";
}

/// <summary>
/// The arpay schema's migration scripts. They are never applied at startup or by a setting: an administrator applies them
/// on Admin > Database Updates (see SchemaAdmin), where each one is explained first.
/// </summary>
public static class ArPaymentsSchema
{
    public static MigrationRunner CreateRunner() =>
        new(MigrationRunner.LoadEmbedded(typeof(ArPaymentsSchema).Assembly, "AIToolbox.Web.ArPayments.Migrations."), ArPaymentsTool.Schema);
}

public static class ArPaymentsServiceCollectionExtensions
{
    public static IServiceCollection AddArPayments(this IServiceCollection services)
    {
        services.AddSingleton<ArPaymentRepository>();
        services.AddScoped<ArPaymentExtractionService>();
        return services;
    }
}
