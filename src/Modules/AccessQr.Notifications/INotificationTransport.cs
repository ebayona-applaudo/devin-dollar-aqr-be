namespace AccessQr.Notifications;

public interface INotificationTransport
{
    Task<NotificationSendOutcome> SendAsync(string recipient, string subject, string html, InlineQrImage? qr,
        CancellationToken cancellationToken);
}

public enum NotificationSendResult
{
    Sent, PermanentFailure, TransientFailure
}

public sealed record NotificationSendOutcome(NotificationSendResult Result, string? Reason = null);
