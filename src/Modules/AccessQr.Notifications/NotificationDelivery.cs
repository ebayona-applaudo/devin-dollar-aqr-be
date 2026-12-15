using System.Security.Cryptography;
using System.Text.Json;
using AccessQr.Notifications.Domain;
using AccessQr.Notifications.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;

namespace AccessQr.Notifications;

public sealed record DeliverNotification(Guid Id, int Attempt = 0);

public static class DeliverNotificationHandler
{
    [NonTransactional]
    public static async Task Handle(DeliverNotification message, NotificationDelivery delivery,
        CancellationToken cancellationToken) =>
        await delivery.SendAsync(message, null, null, cancellationToken);
}

public sealed class NotificationDelivery
{
    internal const string ProtectionPurpose = "AccessQr.Notifications.TemplateData.v1";
    private readonly NotificationsContextFactory _contexts;
    private readonly INotificationTransport _transport;
    private readonly RecipientEligibility _recipients;
    private readonly IDbContextOutbox _outbox;
    private readonly NotificationOptions _options;
    private readonly NotificationQueue _queue;
    private readonly IUtcClock _clock;
    private readonly IDataProtector _protector;
    private readonly ILogger<NotificationDelivery> _logger;

    public NotificationDelivery(NotificationsContextFactory contexts, INotificationTransport transport,
        RecipientEligibility recipients, IDbContextOutbox outbox, IOptions<NotificationOptions> options, NotificationQueue queue,
        IUtcClock clock, IDataProtectionProvider protection, ILogger<NotificationDelivery> logger)
    {
        _contexts = contexts;
        _transport = transport;
        _recipients = recipients;
        _outbox = outbox;
        _options = options.Value;
        _queue = queue;
        _clock = clock;
        _protector = protection.CreateProtector(ProtectionPurpose);
        _logger = logger;
    }

    internal async Task<NotificationResult> SendAsync(DeliverNotification message, JsonElement? immediateData, InlineQrImage? qr,
        CancellationToken cancellationToken)
    {
        var resource = $"accessqr-notification:{message.Id:D}";
        await using var db = _contexts.Create();
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource={resource}, @LockMode='Exclusive', @LockOwner='Session';
                IF @result < 0 THROW 51000, 'Could not acquire notification delivery lock.', 1;
                """, cancellationToken);
            try
            {
                return await DeliverOnceAsync(db, message, immediateData, qr, cancellationToken);
            }
            finally
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    EXEC sys.sp_releaseapplock @Resource={resource}, @LockOwner='Session';
                    """, CancellationToken.None);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private async Task<NotificationResult> DeliverOnceAsync(NotificationsDbContext db, DeliverNotification message,
        JsonElement? immediateData, InlineQrImage? qr, CancellationToken cancellationToken)
    {
        var notification = await db.Notifications.SingleAsync(item => item.Id == message.Id, cancellationToken);
        if (notification.Status != NotificationStatus.Pending || notification.AttemptCount != message.Attempt)
            return NotificationService.Result(notification);

        var at = _clock.UtcNow;
        var started = await db.Notifications
            .Where(item => item.Id == message.Id && item.Status == NotificationStatus.Pending && item.SendingStartedAt == null)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.SendingStartedAt, at), cancellationToken);
        await db.Entry(notification).ReloadAsync(cancellationToken);
        if (notification.Status != NotificationStatus.Pending)
            return NotificationService.Result(notification);

        var template = await db.Templates.AsNoTracking().SingleAsync(item => item.Id == notification.TemplateId,
            cancellationToken);
        var (outcome, transport, recordAttempt) = started == 0
            ? (new NotificationSendOutcome(NotificationSendResult.TransientFailure, "SMTP_OUTCOME_UNKNOWN"), false, true)
            : await AttemptAsync(notification, template, immediateData, qr, cancellationToken);

        if (recordAttempt)
        {
            notification.RecordAttempt();
            db.Attempts.Add(new NotificationAttempt(notification, template.Version, notification.SendingStartedAt ?? at,
                outcome.Reason));
        }

        var canRetry = immediateData is null && (transport || outcome.Reason is "DIRECTORY_TIMEOUT" or "DIRECTORY_UNAVAILABLE");
        var decision = DeliveryDecision.For(notification.Type, outcome.Result, canRetry,
            notification.AttemptCount, _options.RetryDelays, _clock.UtcNow);
        await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
        _outbox.Enroll(db);
        if (decision.RetryAt is { } retryAt)
        {
            notification.RetryAt(retryAt, outcome.Reason);
            await _outbox.ScheduleAsync(new DeliverNotification(notification.Id, notification.AttemptCount), retryAt);
        }
        else
        {
            notification.Finish(decision.Status, outcome.Reason);
        }

        _queue.AppendAudit(db, notification, decision.RetryAt is not null ? "NOTIFICATION_RETRY_SCHEDULED"
            : outcome.Result == NotificationSendResult.Sent ? "NOTIFICATION_SENT" : "NOTIFICATION_FAILED", template.Version);

        var raisedDegradation = transport && outcome.Result != NotificationSendResult.PermanentFailure
            && await UpdateOutageAsync(db, notification, outcome.Result, CancellationToken.None);
        if (decision.Alert)
            await QueueAlertAsync(db, notification, NotificationType.DeliveryPermanentlyFailed, CancellationToken.None);

        await _outbox.SaveChangesAndFlushMessagesAsync(CancellationToken.None);
        if (raisedDegradation)
            _logger.LogCritical("Email service is degraded after more than {Threshold} of transient SMTP failures.",
                _options.DegradationThreshold);
        if (outcome.Reason is not null)
            _logger.LogWarning("Notification {NotificationId} failed with {Reason}.", notification.Id, outcome.Reason);
        return NotificationService.Result(notification);
    }

    private async Task<bool> UpdateOutageAsync(NotificationsDbContext db, Notification notification,
        NotificationSendResult result, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlRawAsync("""
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource='accessqr-email-outage', @LockMode='Exclusive', @LockOwner='Transaction';
            IF @result < 0 THROW 51000, 'Could not acquire email outage lock.', 1;
            """, cancellationToken);

        var outage = await db.EmailOutages.SingleOrDefaultAsync(cancellationToken);
        if (result == NotificationSendResult.Sent)
        {
            if (outage is not null)
                db.EmailOutages.Remove(outage);
            return false;
        }

        var at = _clock.UtcNow;
        if (outage is null)
        {
            db.EmailOutages.Add(new EmailOutage(at));
            return false;
        }

        if (!DeliveryDecision.CanRaiseServiceAlert(notification.Type) || !outage.RaiseAlert(at, _options.DegradationThreshold))
            return false;

        await QueueAlertAsync(db, notification, NotificationType.EmailServiceDegraded, cancellationToken);
        return true;
    }

    private async Task QueueAlertAsync(NotificationsDbContext db, Notification source, NotificationType type,
        CancellationToken cancellationToken)
    {
        var data = JsonSerializer.SerializeToElement(new { notificationId = source.Id });
        var trigger = new NotificationTrigger("system", type.ToString(), source.CorrelationId);
        await _queue.EnqueueAsync(db, db, _outbox, new NotificationRequest(type,
            NotificationRecipient.SystemAdministrators, data, trigger), cancellationToken);
    }

    private async Task<(NotificationSendOutcome Outcome, bool Transport, bool RecordAttempt)> AttemptAsync(
        Notification notification, NotificationTemplate template, JsonElement? immediateData, InlineQrImage? qr,
        CancellationToken cancellationToken)
    {
        var check = await _recipients.CheckAsync(notification.Recipient, cancellationToken);
        return check switch
        {
            RecipientCheck.Eligible => await SendRenderedAsync(notification, template, immediateData, qr, cancellationToken),
            RecipientCheck.Invalid => (new(NotificationSendResult.PermanentFailure, "INVALID_RECIPIENT"), false, false),
            RecipientCheck.Disabled => (new(NotificationSendResult.PermanentFailure, "DIRECTORY_ACCOUNT_DISABLED"), false, false),
            RecipientCheck.NotFound => (new(NotificationSendResult.PermanentFailure, "DIRECTORY_ACCOUNT_NOT_FOUND"), false, false),
            RecipientCheck.DirectoryTimeout => (new(NotificationSendResult.TransientFailure, "DIRECTORY_TIMEOUT"), false, true),
            _ => (new(NotificationSendResult.TransientFailure, "DIRECTORY_UNAVAILABLE"), false, true)
        };
    }

    private async Task<(NotificationSendOutcome, bool, bool)> SendRenderedAsync(Notification notification, NotificationTemplate template,
        JsonElement? immediateData, InlineQrImage? qr, CancellationToken cancellationToken)
    {
        string subject;
        string html;
        try
        {
            using var stored = immediateData is null
                ? JsonDocument.Parse(_protector.Unprotect(notification.ProtectedData!)) : null;
            var data = immediateData ?? stored!.RootElement;
            subject = EmailTemplate.Parse(template.Subject).Render(data, notification.OffsetHours, html: false);
            html = EmailTemplate.Parse(template.HtmlBody).Render(data, notification.OffsetHours, html: true);
        }
        catch (Exception error) when (error is FormatException or JsonException or CryptographicException)
        {
            return (new(NotificationSendResult.TransientFailure, "TEMPLATE_RENDER_FAILED"), false, true);
        }
        var outcome = await _transport.SendAsync(notification.Recipient!.Trim(), subject, html, qr, cancellationToken);
        if (outcome.Result != NotificationSendResult.Sent && outcome.Reason is null)
            outcome = outcome with { Reason = "SMTP_FAILED" };
        return (outcome, true, true);
    }
}
