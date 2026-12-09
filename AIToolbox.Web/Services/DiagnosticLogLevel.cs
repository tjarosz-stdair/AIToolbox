using Serilog.Core;
using Serilog.Events;

namespace AIToolbox.Web.Services;

/// <summary>
/// Runtime-adjustable minimum log level. Serilog's <see cref="LoggingLevelSwitch"/> is wired into
/// the logger configuration in Program.cs; an admin can raise it to Debug for a bounded window and
/// it drops back to Information on its own when the window ends.
/// <para>
/// State is deliberately in-memory only: an app-pool recycle or restart reverts to Information,
/// which is the safe default for an elevated-verbosity setting that nobody remembers to turn off.
/// </para>
/// </summary>
public sealed class DiagnosticLogLevel : IDisposable
{
    public static readonly TimeSpan MaxDuration = TimeSpan.FromHours(24);

    private readonly object _gate = new();
    private Timer? _revertTimer;
    private DateTimeOffset? _expiresAt;
    private ILogger? _logger;

    public LoggingLevelSwitch Switch { get; } = new(LogEventLevel.Information);

    /// <summary>
    /// True while debug logging is on. Read by the log filters in Program.cs on every event, so it
    /// must stay cheap and lock-free.
    /// </summary>
    public bool IsElevated => Switch.MinimumLevel <= LogEventLevel.Debug;

    public DateTimeOffset? ExpiresAt
    {
        get
        {
            lock (_gate)
            {
                return _expiresAt;
            }
        }
    }

    /// <summary>Supplies the logger used to record the automatic revert; set once DI is available.</summary>
    public void SetLogger(ILogger logger) => _logger ??= logger;

    public void Elevate(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), "Duration must be positive.");
        }

        if (duration > MaxDuration)
        {
            duration = MaxDuration;
        }

        lock (_gate)
        {
            _revertTimer?.Dispose();
            _expiresAt = DateTimeOffset.Now.Add(duration);
            Switch.MinimumLevel = LogEventLevel.Debug;
            _revertTimer = new Timer(_ => RevertFromTimer(), null, duration, Timeout.InfiniteTimeSpan);
        }
    }

    public void Revert()
    {
        lock (_gate)
        {
            _revertTimer?.Dispose();
            _revertTimer = null;
            _expiresAt = null;
            Switch.MinimumLevel = LogEventLevel.Information;
        }
    }

    private void RevertFromTimer()
    {
        Revert();
        // After the switch is back at Information, so this line is itself always written.
        _logger?.LogInformation("Debug logging window ended; log level reverted to Information.");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _revertTimer?.Dispose();
            _revertTimer = null;
        }
    }
}
