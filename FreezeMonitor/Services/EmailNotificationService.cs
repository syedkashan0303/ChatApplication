using System.Net;
using System.Net.Mail;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SignalRMVC.FreezeMonitor.Configuration;
using SignalRMVC.FreezeMonitor.Models;

namespace SignalRMVC.FreezeMonitor.Services;

public sealed class EmailNotificationService
{
    private readonly IOptionsMonitor<FreezeMonitorOptions> _options;
    private readonly ILogger _logger;

    public EmailNotificationService(
        IOptionsMonitor<FreezeMonitorOptions> options,
        ILoggerFactory loggerFactory)
    {
        _options = options;
        _logger = loggerFactory.CreateLogger("FreezeMonitor");
    }

    public async Task SendHealthAlertEmailAsync(
        string subject,
        string title,
        string detail,
        HealthSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        var smtpOptions = _options.CurrentValue.SMTP;
        if (!TryBuildMailMessage(smtpOptions, subject, BuildHealthAlertHtml(title, detail, snapshot), out var mailMessage))
        {
            return;
        }

        using (mailMessage)
        using (var client = CreateSmtpClient(smtpOptions))
        {
            try
            {
                await client.SendMailAsync(mailMessage, cancellationToken);
                _logger.LogWarning("Health alert email sent: {Subject}", subject);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Failed to send health alert email: {Subject}", subject);
            }
        }
    }

    public async Task SendIncidentEmailAsync(IncidentReport incidentReport, CancellationToken cancellationToken = default)
    {
        var smtpOptions = _options.CurrentValue.SMTP;
        if (!TryBuildMailMessage(
                smtpOptions,
                $"[FREEZE MONITOR ALERT] Incident {incidentReport.IncidentId} - {incidentReport.MachineName} ({incidentReport.StatusLevel})",
                BuildHtmlBody(incidentReport),
                out var mailMessage))
        {
            return;
        }

        try
        {
            using (mailMessage)
            {
                var summaryPath = Path.Combine(incidentReport.DirectoryPath, "Summary.json");
                if (File.Exists(summaryPath))
                {
                    mailMessage.Attachments.Add(new Attachment(summaryPath, "application/json"));
                }

                using var client = CreateSmtpClient(smtpOptions);
                await client.SendMailAsync(mailMessage, cancellationToken);
                _logger.LogInformation("Incident notification email successfully sent for Incident ID {IncidentId}", incidentReport.IncidentId);
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Failed to send incident email notification for Incident ID {IncidentId}", incidentReport.IncidentId);
        }
    }

    private bool TryBuildMailMessage(SmtpOptions smtpOptions, string subject, string htmlBody, out MailMessage mailMessage)
    {
        mailMessage = new MailMessage();
        if (!smtpOptions.Enabled)
        {
            _logger.LogInformation("SMTP email notifications are disabled.");
            mailMessage.Dispose();
            return false;
        }

        if (string.IsNullOrWhiteSpace(smtpOptions.Host) || smtpOptions.ToEmails == null || !smtpOptions.ToEmails.Any(e => !string.IsNullOrWhiteSpace(e)))
        {
            _logger.LogWarning("SMTP host or recipient list is not configured. Email skipped.");
            mailMessage.Dispose();
            return false;
        }

        try
        {
            mailMessage.From = new MailAddress(
                string.IsNullOrWhiteSpace(smtpOptions.FromEmail) ? smtpOptions.Username : smtpOptions.FromEmail,
                string.IsNullOrWhiteSpace(smtpOptions.FromName) ? "Freeze Monitor" : smtpOptions.FromName);
            foreach (var recipient in smtpOptions.ToEmails.Where(e => !string.IsNullOrWhiteSpace(e)))
            {
                mailMessage.To.Add(recipient.Trim());
            }
            mailMessage.Subject = subject;
            mailMessage.IsBodyHtml = true;
            mailMessage.Body = htmlBody;
            return true;
        }
        catch (Exception exception)
        {
            mailMessage.Dispose();
            _logger.LogError(exception, "Could not prepare SMTP notification email.");
            return false;
        }
    }

    private static SmtpClient CreateSmtpClient(SmtpOptions smtpOptions)
    {
        var client = new SmtpClient(smtpOptions.Host, smtpOptions.Port > 0 ? smtpOptions.Port : 587)
        {
            EnableSsl = smtpOptions.UseSSL,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            UseDefaultCredentials = false
        };
        if (!string.IsNullOrWhiteSpace(smtpOptions.Username))
        {
            client.Credentials = new NetworkCredential(smtpOptions.Username, smtpOptions.Password ?? string.Empty);
        }
        return client;
    }

    private static string BuildHealthAlertHtml(string title, string detail, HealthSnapshot snapshot)
    {
        var tp = snapshot.ThreadPool;
        var sql = snapshot.Sql;
        static string E(string value) => System.Net.WebUtility.HtmlEncode(value);
        return $@"<!doctype html><html><body style='font-family:Arial,sans-serif;color:#172033'>
<h2>Server health alert: {E(title)}</h2><p>{E(detail)}</p>
<table cellpadding='7' cellspacing='0' border='1' style='border-collapse:collapse;border-color:#ccd3df'>
<tr><th align='left'>Time (UTC)</th><td>{snapshot.TimestampUtc:yyyy-MM-dd HH:mm:ss}</td></tr>
<tr><th align='left'>Machine / process</th><td>{E(snapshot.MachineName)} / {snapshot.ProcessId}</td></tr>
<tr><th align='left'>CPU</th><td>{snapshot.CpuUsagePercent:F1}%</td></tr>
<tr><th align='left'>Memory</th><td>{snapshot.WorkingSetBytes / (1024 * 1024)} MB working set; {snapshot.ManagedMemoryBytes / (1024 * 1024)} MB managed</td></tr>
<tr><th align='left'>Thread pool</th><td>{tp.AvailableWorkerThreads} workers free; {tp.PendingWorkItems} queued; {tp.ThreadCount} process threads</td></tr>
<tr><th align='left'>Requests</th><td>{snapshot.PendingRequests} pending; {snapshot.LongRunningRequests} long-running</td></tr>
<tr><th align='left'>Database</th><td>{(sql.IsHealthy ? "Healthy" : "FAILED")}; {sql.TotalTimeMilliseconds:F0} ms; {E(sql.ErrorMessage ?? "")}</td></tr>
<tr><th align='left'>SignalR</th><td>{snapshot.ActiveSignalRConnections} active connections; {snapshot.ConnectedUsers} users</td></tr>
<tr><th align='left'>Last error</th><td>{E(snapshot.LastError ?? "None")}</td></tr>
</table><p style='color:#667085;font-size:12px'>Automatic alert from Freeze Monitor. Review the Diagnostics dashboard for details.</p></body></html>";
    }

    private static string BuildHtmlBody(IncidentReport incident)
    {
        var h = incident.Health;
        var env = incident.Environment;
        var sql = incident.Sql;
        var tp = incident.ThreadPool;
        var sig = incident.SignalR;

        var appVersion = env?.ApplicationVersion ?? "1.0.0";
        var envName = env?.EnvironmentName ?? "Production";
        var osVersion = env?.OsVersion ?? "--";
        var runtimeVersion = env?.DotNetRuntimeVersion ?? "--";
        var uptimeHours = env != null ? env.ApplicationUptime.TotalHours.ToString("F2") : (h != null ? TimeSpan.FromSeconds(h.ApplicationUptimeSeconds).TotalHours.ToString("F2") : "0");

        var minWorker = tp != null ? tp.MinimumWorkerThreads : 0;
        var maxWorker = tp != null ? tp.MaximumWorkerThreads : 0;
        var availWorker = tp != null ? tp.AvailableWorkerThreads : 0;
        var availIo = tp != null ? tp.AvailableIoThreads : 0;

        var sqlStatus = sql != null && sql.IsHealthy ? "HEALTHY" : "FAILED";
        var sqlTime = sql != null ? sql.TotalTimeMilliseconds.ToString("F1") : "0";

        var sigConn = sig != null ? sig.CurrentConnections : (h != null ? h.ActiveSignalRConnections : 0);
        var sigUsers = sig != null ? sig.ConnectedUsers : (h != null ? h.ConnectedUsers : 0);

        var cpu = h != null ? h.CpuUsagePercent.ToString("F1") : "0";
        var workingSetMb = h != null ? (h.WorkingSetBytes / (1024 * 1024)).ToString("N0") : "0";
        var pendingReq = h != null ? h.PendingRequests : 0;

        static string E(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

        return $@"
        <!DOCTYPE html>
        <html>
        <head>
            <style>
                body {{ font-family: Arial, sans-serif; background-color: #1a1d21; color: #e1e1e1; padding: 20px; }}
                .card {{ background-color: #24282e; border-radius: 8px; padding: 20px; margin-bottom: 15px; border: 1px solid #363c44; }}
                .badge-alert {{ background-color: #dc3545; color: white; padding: 4px 10px; border-radius: 4px; font-weight: bold; }}
                table {{ width: 100%; border-collapse: collapse; margin-top: 10px; }}
                th, td {{ padding: 8px 12px; border-bottom: 1px solid #363c44; text-align: left; }}
                th {{ background-color: #2c323b; color: #a0a0a0; }}
            </style>
        </head>
        <body>
            <div class=""card"">
                <h2>🚨 Freeze Monitor Alert - <span class=""badge-alert"">{E(incident.StatusLevel.ToString())}</span></h2>
                <p><strong>Incident ID:</strong> {E(incident.IncidentId)}</p>
                <p><strong>Reason:</strong> {E(incident.Reason)}</p>
                <p><strong>Timestamp:</strong> {incident.TimestampUtc:yyyy-MM-dd HH:mm:ss} UTC</p>
                <p><strong>Incident Directory:</strong> <code>{E(incident.DirectoryPath)}</code></p>
            </div>

            <div class=""card"">
                <h3>Environment & System Metrics</h3>
                <table>
                    <tr><th>Machine Name</th><td>{E(incident.MachineName)}</td></tr>
                    <tr><th>Application Version</th><td>{E(appVersion)}</td></tr>
                    <tr><th>Environment</th><td>{E(envName)}</td></tr>
                    <tr><th>OS Version</th><td>{E(osVersion)}</td></tr>
                    <tr><th>.NET Runtime</th><td>{E(runtimeVersion)}</td></tr>
                    <tr><th>Application Uptime</th><td>{uptimeHours} hours</td></tr>
                    <tr><th>CPU Usage</th><td>{cpu}%</td></tr>
                    <tr><th>Memory (Working Set)</th><td>{workingSetMb} MB</td></tr>
                    <tr><th>ThreadPool Worker Threads</th><td>{availWorker} available / {minWorker} min / {maxWorker} max</td></tr>
                    <tr><th>ThreadPool Completion Port</th><td>{availIo} available</td></tr>
                    <tr><th>SQL Status</th><td>{sqlStatus} ({sqlTime} ms)</td></tr>
                    <tr><th>SignalR Connections</th><td>{sigConn} active connections ({sigUsers} users)</td></tr>
                    <tr><th>Pending Requests</th><td>{pendingReq}</td></tr>
                </table>
            </div>

            <p style=""font-size: 12px; color: #888;"">This is an automated operational alert generated by Production Freeze Monitor.</p>
        </body>
        </html>
        ";
    }
}
