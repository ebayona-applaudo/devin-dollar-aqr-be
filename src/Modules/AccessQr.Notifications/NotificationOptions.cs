using MailKit.Security;

namespace AccessQr.Notifications;

public sealed class SmtpOptions
{
    public const string Section = "Smtp";

    public string Host { get; init; } = "";
    public int Port { get; init; }
    public string Username { get; init; } = "";
    public string Password { get; init; } = "";
    public string SenderAddress { get; init; } = "";
    public string SenderName { get; init; } = "AccessQR";
    public SecureSocketOptions Security { get; init; } = SecureSocketOptions.StartTls;
    public int TimeoutSeconds { get; init; } = 30;
}

public sealed class NotificationOptions
{
    public const string Section = "Email";
    internal static TimeSpan[] DefaultRetryDelays() =>
        [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromDays(1)];

    public string Language { get; init; } = "es";
    public string BackofficeBaseUrl { get; init; } = "";
    public string WebAppBaseUrl { get; init; } = "";
    public Dictionary<NotificationType, bool> EnabledTypes { get; init; } = [];
    public string KeyRingPath { get; init; } = "";
    public TimeSpan[] RetryDelays { get; set; } = [];
    public TimeSpan DegradationThreshold { get; init; } = TimeSpan.FromHours(1);
    public int MaxConcurrency { get; init; } = 3;

    internal bool IsEnabled(NotificationType type) => EnabledTypes.GetValueOrDefault(type, true);

    internal string BaseUrl(NotificationType type) => type switch
    {
        NotificationType.BuildingAdministratorInvitation or NotificationType.BUILDING_ADMIN_DISABLED_AD
        or NotificationType.BUILDING_ADMIN_PRINCIPAL_MISSING or NotificationType.APPROVER_DISABLED_AD
        or NotificationType.HikCentralProfileMonitoringResult => BackofficeBaseUrl,
        _ => WebAppBaseUrl
    };
}
