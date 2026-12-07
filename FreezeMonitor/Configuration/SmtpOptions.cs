namespace SignalRMVC.FreezeMonitor.Configuration;

public sealed class SmtpOptions
{
    public bool Enabled { get; set; } = true;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 587;
    public bool UseSSL { get; set; } = true;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string FromEmail { get; set; } = string.Empty;
    public string FromName { get; set; } = "Freeze Monitor";
    public List<string> ToEmails { get; set; } = new();
}
