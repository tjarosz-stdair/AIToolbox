using AIToolbox.Web.Security;
using AIToolbox.Web.Services;
using AIToolbox.Web.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AIToolbox.Web.Controllers;

[Authorize(Policy = "AdminOnly")]
[Route("Admin/DiagnosticLogging")]
public sealed class DiagnosticLoggingController : Controller
{
    private readonly DiagnosticLogLevel _logLevel;
    private readonly ILogger<DiagnosticLoggingController> _logger;

    public DiagnosticLoggingController(DiagnosticLogLevel logLevel, ILogger<DiagnosticLoggingController> logger)
    {
        _logLevel = logLevel;
        _logger = logger;
    }

    [HttpGet("")]
    public IActionResult Index()
    {
        return View(new DiagnosticLoggingViewModel
        {
            IsElevated = _logLevel.IsElevated,
            ExpiresAt = _logLevel.ExpiresAt
        });
    }

    [HttpPost("enable")]
    [ValidateAntiForgeryToken]
    public IActionResult Enable(string duration)
    {
        var now = DateTimeOffset.Now;
        TimeSpan window;
        switch (duration)
        {
            case "15m":
                window = TimeSpan.FromMinutes(15);
                break;
            case "1h":
                window = TimeSpan.FromHours(1);
                break;
            case "4h":
                window = TimeSpan.FromHours(4);
                break;
            case "midnight":
                // Server-local midnight, i.e. the same day boundary the daily log files roll on.
                window = now.Date.AddDays(1) - now.DateTime;
                break;
            default:
                TempData["StatusMessage"] = "Pick one of the listed durations.";
                return RedirectToAction(nameof(Index));
        }

        _logLevel.Elevate(window);
        _logger.LogInformation(
            "Debug logging enabled by {Admin} until {ExpiresAt:yyyy-MM-dd HH:mm:ss zzz}.",
            User.GetEmailAddress() ?? User.Identity?.Name,
            _logLevel.ExpiresAt);
        TempData["StatusMessage"] = "Debug logging enabled.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("disable")]
    [ValidateAntiForgeryToken]
    public IActionResult Disable()
    {
        _logLevel.Revert();
        _logger.LogInformation("Debug logging disabled by {Admin}.", User.GetEmailAddress() ?? User.Identity?.Name);
        TempData["StatusMessage"] = "Debug logging turned off.";
        return RedirectToAction(nameof(Index));
    }
}
