using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SignalRMVC.FreezeMonitor.Configuration;
using SignalRMVC.FreezeMonitor.Models;
using SignalRMVC.FreezeMonitor.Services;

namespace SignalRMVC.FreezeMonitor.Controllers;

/// <summary>
/// Write-only endpoints called by freeze-monitor.js from every logged-in user's browser.
/// They expose no data; everything that shows diagnostics lives in DiagnosticsController (Manager only).
/// </summary>
[ApiController]
[Authorize]
[Route("diagnostics")]
public sealed class DiagnosticsClientController : ControllerBase
{
    private readonly FreezeDetectionService _freezeDetectionService;
    private readonly HubDiagnosticsService _hubDiagnostics;
    private readonly IOptionsMonitor<FreezeMonitorOptions> _options;
    private readonly ILogger<DiagnosticsClientController> _logger;

    public DiagnosticsClientController(
        FreezeDetectionService freezeDetectionService,
        HubDiagnosticsService hubDiagnostics,
        IOptionsMonitor<FreezeMonitorOptions> options,
        ILogger<DiagnosticsClientController> logger)
    {
        _freezeDetectionService = freezeDetectionService;
        _hubDiagnostics = hubDiagnostics;
        _options = options;
        _logger = logger;
    }

    [HttpGet("heartbeat")]
    public IActionResult Heartbeat()
    {
        if (!DiagnosticsEnabled())
        {
            return NotFound();
        }

        _freezeDetectionService.RecordHeartbeatSuccess();
        return Ok(new { status = "healthy", timestamp = DateTimeOffset.UtcNow });
    }

    [HttpPost("browser")]
    public IActionResult PostBrowserDiagnostics([FromBody] BrowserDiagnosticsPayload payload)
    {
        if (!DiagnosticsEnabled())
        {
            return NotFound();
        }

        if (payload == null)
        {
            return BadRequest(new { status = "invalid_payload" });
        }

        if (payload.ConsecutiveHeartbeatFailures > 0)
        {
            _freezeDetectionService.RecordHeartbeatFailure();
        }

        static string TrimMax(string? value, int maxLength)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Length <= maxLength ? value : value[..maxLength];
        }

        var safeClientId = TrimMax(payload.ClientId, 128);
        var safeUrl = TrimMax(payload.Url, 512);
        var safeSignalRState = TrimMax(payload.SignalRState, 64);
        var safeRecentErrors = payload.RecentErrorLogs?
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .TakeLast(15)
            .Select(e => TrimMax(e, 500))
            .ToList();

        _hubDiagnostics.RecordClientReport(new ClientReport(
            DateTimeOffset.UtcNow,
            string.IsNullOrEmpty(safeClientId) ? "unknown" : safeClientId,
            User.Identity?.Name,
            safeUrl,
            safeSignalRState,
            Math.Clamp(payload.ConsecutiveHeartbeatFailures, 0, 10000),
            Math.Clamp(payload.AjaxFailuresCount, 0, 10000),
            Math.Clamp(payload.UnhandledErrorsCount, 0, 10000) + Math.Clamp(payload.PromiseRejectionsCount, 0, 10000),
            payload.IsOnline,
            safeRecentErrors?.LastOrDefault()));

        _logger.LogWarning(
            "Browser diagnostics alert received from Client {ClientId} at {Url}. Errors: {Errors}, AJAX Failures: {AjaxFailures}, ConsecutiveHeartbeatFailures: {HeartbeatFailures}, SignalRState: {SignalRState}",
            string.IsNullOrEmpty(safeClientId) ? "unknown" : safeClientId,
            safeUrl,
            Math.Clamp(payload.UnhandledErrorsCount, 0, 10000),
            Math.Clamp(payload.AjaxFailuresCount, 0, 10000),
            Math.Clamp(payload.ConsecutiveHeartbeatFailures, 0, 10000),
            safeSignalRState);

        return Ok(new { status = "recorded" });
    }

    private bool DiagnosticsEnabled()
    {
        var options = _options.CurrentValue;
        return options.Enabled && options.EnableDiagnosticsApi;
    }
}
