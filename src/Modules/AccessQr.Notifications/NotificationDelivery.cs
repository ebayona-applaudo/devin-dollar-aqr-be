using System.Security.Cryptography;
using System.Text.Json;
using AccessQr.Notifications.Domain;
using AccessQr.Notifications.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wolverine.Attributes;

namespace AccessQr.Notifications;

public sealed record DeliverNotification(Guid Id);

public static class DeliverNotificationHandler
{
    [NonTransactional]
    public static async Task Handle(DeliverNotification message, NotificationDelivery delivery,
        CancellationToken cancellationToken) =>
        await delivery.SendAsync(message.Id, null, null, cancellationToken);
}

public sealed class NotificationDelivery
{
    internal const string ProtectionPurpose = "AccessQr.Notifications.TemplateData.v1";
    private readonly NotificationsContextFactory _contexts;
    private readonly SmtpNotificationSender _smtp;
    private readonly IAuditWriter _audit;
    private readonly IUtcClock _clock;
    private readonly IDataProtector _protector;
    private readonly ILogger<NotificationDelivery> _logger;

    public NotificationDelivery(NotificationsContextFactory contexts, SmtpNotificationSender smtp, IAuditWriter audit,
        IUtcClock clock, IDataProtectionProvider protection, ILogger<NotificationDelivery> logger)
    {
        _contexts = contexts;
        _smtp = smtp;
        _audit = audit;
        _clock = clock;
        _protector = protection.CreateProtector(ProtectionPurpose);
        _logger = logger;
    }

    internal async Task<NotificationResult> SendAsync(Guid id, JsonElement? immediateData, InlineQrImage? qr,
        CancellationToken cancellationToken)
    {
        var resource = $"accessqr-notification:{id:D}";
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
                return await DeliverOnceAsync(db, id, immediateData, qr, cancellationToken);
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

    private async Task<NotificationResult> DeliverOnceAsync(NotificationsDbContext db, Guid id,
        JsonElement? immediateData, InlineQrImage? qr, CancellationToken cancellationToken)
    {
        var at = _clock.UtcNow;
        var started = await db.Notifications
            .Where(item => item.Id == id && item.Status == NotificationStatus.Pending && item.SendingStartedAt == null)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.SendingStartedAt, at), cancellationToken);
        var notification = await db.Notifications.SingleAsync(item => item.Id == id, cancellationToken);
        if (notification.Status != NotificationStatus.Pending)
            return NotificationService.Result(notification);

        var template = await db.Templates.AsNoTracking().SingleAsync(item => item.Id == notification.TemplateId,
            cancellationToken);
        var error = started == 0
            ? "SMTP_OUTCOME_UNKNOWN"
            : await SendRenderedAsync(notification, template, immediateData, qr, cancellationToken);
        notification.Finish(error is null ? NotificationStatus.Sent : NotificationStatus.PermanentlyFailed, error);
        db.Attempts.Add(new NotificationAttempt(notification, template.Version, notification.SendingStartedAt ?? at, error));
        NotificationService.AppendAudit(_audit, db, notification,
            error is null ? "NOTIFICATION_SENT" : "NOTIFICATION_FAILED", template.Version);
        await db.SaveChangesAsync(CancellationToken.None);

        if (error is not null)
            _logger.LogWarning("Notification {NotificationId} failed with {Reason}.", id, error);
        return NotificationService.Result(notification);
    }

    private async Task<string?> SendRenderedAsync(Notification notification, NotificationTemplate template,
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
            return "TEMPLATE_RENDER_FAILED";
        }
        return await _smtp.SendAsync(notification.Recipient!, subject, html, qr, cancellationToken);
    }
}
