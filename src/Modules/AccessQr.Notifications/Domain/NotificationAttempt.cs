using AccessQr.SharedKernel.Domain;

namespace AccessQr.Notifications.Domain;

public sealed class NotificationAttempt : Entity
{
    private NotificationAttempt() { }

    internal NotificationAttempt(Notification notification, int version, DateTimeOffset attemptedAt, string? error)
    {
        NotificationId = notification.Id;
        Type = notification.Type;
        Recipient = notification.Recipient!;
        Trigger = notification.Trigger;
        TemplateVersion = version;
        AttemptedAt = attemptedAt;
        Error = error;
    }

    public Guid NotificationId { get; private set; }
    public NotificationType Type { get; private set; }
    public string Recipient { get; private set; } = "";
    public string Trigger { get; private set; } = "";
    public int TemplateVersion { get; private set; }
    public DateTimeOffset AttemptedAt { get; private set; }
    public string Result => Error is null ? "Sent" : "Failed";
    public string? Error { get; private set; }
}
