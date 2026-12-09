namespace AIToolbox.Web.ViewModels;

public sealed class DiagnosticLoggingViewModel
{
    public bool IsElevated { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }
}
