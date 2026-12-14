using AccessQr.SharedKernel.Domain;

namespace AccessQr.Notifications.Domain;

public sealed class NotificationTemplate : Entity
{
    private NotificationTemplate() { }

    public NotificationTemplate(NotificationType type, int version, string subject, string htmlBody,
        DateTimeOffset createdAt, string author)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(author);
        _ = EmailTemplate.Parse(subject);
        _ = EmailTemplate.Parse(htmlBody);
        Type = type;
        Version = version;
        Subject = subject;
        HtmlBody = htmlBody;
        CreatedAt = createdAt.ToUniversalTime();
        Author = author;
    }

    public NotificationType Type { get; private set; }
    public int Version { get; private set; }
    public string Subject { get; private set; } = "";
    public string HtmlBody { get; private set; } = "";
    public DateTimeOffset CreatedAt { get; private set; }
    public string Author { get; private set; } = "";
}
