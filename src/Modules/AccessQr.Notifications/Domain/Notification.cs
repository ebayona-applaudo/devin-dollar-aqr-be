using AccessQr.SharedKernel.Domain;

namespace AccessQr.Notifications.Domain;

public sealed class Notification : Entity
{
    private Notification() { }

    internal Notification(NotificationType type, Guid? templateId, string? recipient,
        string? protectedData, int offsetHours, NotificationTrigger trigger, DateTimeOffset createdAt,
        NotificationStatus status, string? reason, string? idempotencyKey, Guid? resolvedRequestId, Guid? requesterUserId,
        Guid? directoryPersonId)
    {
        Type = type;
        TemplateId = templateId;
        Recipient = recipient;
        ProtectedData = protectedData;
        OffsetHours = offsetHours;
        Actor = trigger.Actor;
        Trigger = trigger.Event;
        CorrelationId = trigger.CorrelationId;
        IpAddress = trigger.IpAddress;
        CreatedAt = createdAt;
        Status = status;
        Reason = reason;
        IdempotencyKey = idempotencyKey;
        ResolvedRequestId = resolvedRequestId;
        RequesterUserId = requesterUserId;
        DirectoryPersonId = directoryPersonId;
    }

    public NotificationType Type { get; private set; }
    public Guid? TemplateId { get; private set; }
    public string? Recipient { get; private set; }
    internal string? ProtectedData { get; private set; }
    public int OffsetHours { get; private set; }
    public string Actor { get; private set; } = "";
    public string Trigger { get; private set; } = "";
    public string CorrelationId { get; private set; } = "";
    public string? IpAddress { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? SendingStartedAt { get; private set; }
    public int AttemptCount { get; private set; }
    public DateTimeOffset? NextRetryAt { get; private set; }
    public NotificationStatus Status { get; private set; }
    public string? Reason { get; private set; }
    public string? IdempotencyKey { get; private set; }
    public Guid? ResolvedRequestId { get; private set; }
    public Guid? RequesterUserId { get; private set; }
    internal Guid? DirectoryPersonId { get; private set; }

    internal void Finish(NotificationStatus status, string? reason)
    {
        Status = status;
        Reason = reason;
        ProtectedData = null;
        NextRetryAt = null;
    }

    internal void RecordAttempt() => AttemptCount++;

    internal void RetryAt(DateTimeOffset at, string? reason)
    {
        NextRetryAt = at;
        SendingStartedAt = null;
        Reason = reason;
    }
}
