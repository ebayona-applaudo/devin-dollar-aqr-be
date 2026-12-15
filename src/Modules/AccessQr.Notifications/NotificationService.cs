using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AccessQr.Notifications.Domain;
using AccessQr.Notifications.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using MimeKit;
using Wolverine;

namespace AccessQr.Notifications;

public sealed class NotificationService
{
    private readonly NotificationsContextFactory _contexts;
    private readonly ISystemAdministratorRecipients _administrators;
    private readonly IAuditWriter _audit;
    private readonly IUtcClock _clock;
    private readonly IOptions<NotificationOptions> _options;
    private readonly IDataProtector _protector;
    private readonly NotificationDelivery _delivery;

    public NotificationService(NotificationsContextFactory contexts, ISystemAdministratorRecipients administrators,
        IAuditWriter audit, IUtcClock clock, IOptions<NotificationOptions> options, IDataProtectionProvider protection,
        NotificationDelivery delivery)
    {
        _contexts = contexts;
        _administrators = administrators;
        _audit = audit;
        _clock = clock;
        _options = options;
        _protector = protection.CreateProtector(NotificationDelivery.ProtectionPurpose);
        _delivery = delivery;
    }

    public Task<IReadOnlyList<NotificationResult>> EnqueueAsync(ModuleDbContext producer, IMessageContext messages,
        NotificationRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Type is NotificationType.PASSWORD_RESET or NotificationType.PASSWORD_CHANGED)
            throw new ArgumentException("Use the typed password email queue methods.", nameof(request));

        return EnqueueCoreAsync(producer, messages, request, cancellationToken);
    }

    public async Task<NotificationResult> EnqueueRequestResolvedAsync(ModuleDbContext producer, IMessageContext messages,
        RequestResolution resolution, NotificationTrigger trigger, CancellationToken cancellationToken = default)
    {
        var type = resolution.Status switch
        {
            RequestResolutionStatus.Approved or RequestResolutionStatus.PartiallyApproved =>
                NotificationType.REQUEST_APPROVED,
            RequestResolutionStatus.Rejected => NotificationType.REQUEST_REJECTED,
            _ => throw new ArgumentOutOfRangeException(nameof(resolution), "Only resolved requests can be emailed.")
        };
        var partiallyApproved = resolution.Status == RequestResolutionStatus.PartiallyApproved;
        var data = JsonSerializer.SerializeToElement(new
        {
            requestNumber = resolution.RequestNumber,
            firstName = resolution.Requester.FirstName,
            visitors = resolution.VisitorNames,
            startsAt = resolution.StartsAt.ToUniversalTime(),
            endsAt = resolution.EndsAt.ToUniversalTime(),
            approval = partiallyApproved ? "aprobada parcialmente" : "aprobada",
            partiallyApproved,
            fullyApproved = resolution.Status == RequestResolutionStatus.Approved,
            approvedLevels = type == NotificationType.REQUEST_APPROVED
                ? resolution.ApprovedLevels.Select(level => new
                {
                    profile = level.ProfileName, areas = string.Join(", ", level.AreaNames)
                }) : null,
            rejectedLevels = type == NotificationType.REQUEST_REJECTED
                ? resolution.RejectedLevels.Select(level => new
                {
                    profile = level.ProfileName, reasons = string.Join(", ", level.ReasonNames), comment = level.Comment
                }) : null
        });
        var request = new NotificationRequest(type, NotificationRecipient.Email(resolution.Requester.Email), data,
            trigger with { Event = resolution.RequestNumber }, resolution.OffsetHours,
            $"request-resolved:{resolution.RequestId:D}");

        var queued = await EnqueueCoreAsync(producer, messages, request, cancellationToken,
            resolution.RequestId, resolution.Requester.UserId);
        return queued.Single();
    }

    private async Task<IReadOnlyList<NotificationResult>> EnqueueCoreAsync(ModuleDbContext producer, IMessageContext messages,
        NotificationRequest request, CancellationToken cancellationToken, Guid? resolvedRequestId = null,
        Guid? requesterUserId = null)
    {
        // The calling Wolverine handler owns the producer transaction and enrolled message context.
        await using var db = await JoinAsync(producer, cancellationToken);
        if (request.IdempotencyKey is { } key)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > 128 || request.Recipient.Address is null)
                throw new ArgumentException("An idempotency key requires one recipient and 1–128 characters.", nameof(request));

            var resource = $"accessqr-notification-enqueue:{key}";
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource={resource}, @LockMode='Exclusive', @LockOwner='Transaction';
                IF @result < 0 THROW 51000, 'Could not acquire notification enqueue lock.', 1;
                """, cancellationToken);
            var existing = await db.Notifications.SingleOrDefaultAsync(item => item.IdempotencyKey == key, cancellationToken);
            if (existing is not null)
                return [Result(existing)];
        }

        var addresses = request.Recipient.Address is { } address
            ? [address] : await _administrators.ResolveAsync(producer, cancellationToken);
        var notifications = await PrepareAsync(db, request, addresses, persistData: true, cancellationToken,
            resolvedRequestId, requesterUserId);
        await db.SaveChangesAsync(cancellationToken);
        foreach (var notification in notifications.Where(item => item.Status == NotificationStatus.Pending))
            await messages.PublishAsync(new DeliverNotification(notification.Id));

        return notifications.Select(Result).ToArray();
    }

    public Task<PasswordEmailQueueResult> EnqueuePasswordResetAsync(ModuleDbContext producer, IMessageContext messages,
        PasswordEmailRecipient recipient, string resetLink, DateTimeOffset expiresAtUtc, NotificationTrigger trigger,
        int offsetHours, CancellationToken cancellationToken = default)
    {
        if (!TryGetExternalAddress(recipient.Email, out var address))
            return Task.FromResult(new PasswordEmailQueueResult(false, null));
        if (!Uri.TryCreate(resetLink, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            throw new ArgumentException("A password reset link must be an absolute HTTP(S) URL.", nameof(resetLink));

        var request = new NotificationRequest(NotificationType.PASSWORD_RESET, NotificationRecipient.Email(address),
            JsonSerializer.SerializeToElement(new
            {
                firstName = recipient.FirstName, lastName = recipient.LastName,
                resetLink, expiresAt = expiresAtUtc.ToUniversalTime()
            }), trigger, offsetHours);
        var linkHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resetLink)));
        return EnqueuePasswordEmailAsync(producer, messages, request, $"{recipient.UserId:N}:{linkHash}", cancellationToken);
    }

    public Task<PasswordEmailQueueResult> EnqueuePasswordChangedAsync(ModuleDbContext producer, IMessageContext messages,
        PasswordEmailRecipient recipient, DateTimeOffset changedAtUtc, NotificationTrigger trigger,
        int? offsetHours = null, CancellationToken cancellationToken = default)
    {
        if (!TryGetExternalAddress(recipient.Email, out var address))
            return Task.FromResult(new PasswordEmailQueueResult(false, null));

        var request = new NotificationRequest(NotificationType.PASSWORD_CHANGED, NotificationRecipient.Email(address),
            JsonSerializer.SerializeToElement(new
            {
                firstName = recipient.FirstName, lastName = recipient.LastName,
                email = address, changedAt = changedAtUtc.ToUniversalTime()
            }), trigger, offsetHours);
        return EnqueuePasswordEmailAsync(producer, messages, request,
            FormattableString.Invariant($"{recipient.UserId:N}:{changedAtUtc.UtcTicks}"), cancellationToken);
    }

    private async Task<PasswordEmailQueueResult> EnqueuePasswordEmailAsync(ModuleDbContext producer, IMessageContext messages,
        NotificationRequest request, string key, CancellationToken cancellationToken)
    {
        var results = await EnqueueCoreAsync(producer, messages,
            request with { IdempotencyKey = $"{NotificationTypeCode.For(request.Type)}:{key}" }, cancellationToken);
        return new PasswordEmailQueueResult(true, results.Single());
    }

    private static bool TryGetExternalAddress(string email, out string address)
    {
        address = "";
        if (!MailboxAddress.TryParse(email, out var mailbox) || string.IsNullOrEmpty(mailbox.Domain))
            return false;

        var domain = mailbox.Domain.TrimEnd('.');
        if (domain.Equals("dollarcity.com", StringComparison.OrdinalIgnoreCase) ||
            domain.Equals("camco.com.sv", StringComparison.OrdinalIgnoreCase))
            return false;

        address = mailbox.Address;
        return true;
    }

    public async Task<bool> CancelAsync(ModuleDbContext producer, Guid id, CancellationToken cancellationToken = default)
    {
        await using var db = await JoinAsync(producer, cancellationToken);
        var changed = await db.Notifications
            .Where(item => item.Id == id && item.Status == NotificationStatus.Pending && item.SendingStartedAt == null)
            .ExecuteUpdateAsync(update => update
                .SetProperty(item => item.Status, NotificationStatus.Cancelled)
                .SetProperty(item => item.Reason, "CANCELLED_BY_PRODUCER")
                .SetProperty(item => item.ProtectedData, (string?)null), cancellationToken);
        if (changed == 0)
            return false;

        var notification = await db.Notifications.SingleAsync(item => item.Id == id, cancellationToken);
        var version = await db.Templates.Where(item => item.Id == notification.TemplateId)
            .Select(item => (int?)item.Version).SingleOrDefaultAsync(cancellationToken);
        AppendAudit(_audit, db, notification, "NOTIFICATION_CANCELLED", version);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<NotificationResult> SendNowAsync(NotificationRequest request, InlineQrImage? qr = null,
        CancellationToken cancellationToken = default)
    {
        if (request.Type != NotificationType.VisitorQrCode || request.Recipient.Address is not { } address)
            throw new ArgumentException("Immediate sending requires one recipient and the visitor QR type.", nameof(request));

        var data = BuildData(request);
        await using var db = _contexts.Create();
        var notifications = await PrepareAsync(db, request, [address], persistData: false, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        var notification = notifications.Single();
        return notification.Status == NotificationStatus.Pending
            ? await _delivery.SendAsync(notification.Id, data, qr, cancellationToken)
            : Result(notification);
    }

    private async Task<List<Notification>> PrepareAsync(NotificationsDbContext db, NotificationRequest request,
        IReadOnlyList<string> addresses, bool persistData, CancellationToken cancellationToken,
        Guid? resolvedRequestId = null, Guid? requesterUserId = null)
    {
        if (!Enum.IsDefined(request.Type))
            throw new ArgumentOutOfRangeException(nameof(request), "Unknown notification type.");
        var offset = request.OffsetHours ?? -6;
        ArgumentOutOfRangeException.ThrowIfLessThan(offset, -12);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset, 14);

        var template = await db.Templates.AsNoTracking().Where(item => item.Type == request.Type)
            .OrderByDescending(item => item.Version).FirstOrDefaultAsync(cancellationToken);
        var result = new List<Notification>();
        foreach (var recipient in addresses.Distinct(StringComparer.OrdinalIgnoreCase).DefaultIfEmpty())
        {
            var (status, reason) = !_options.Value.IsEnabled(request.Type)
                ? (NotificationStatus.Suppressed, "TYPE_DISABLED")
                : recipient is null ? (NotificationStatus.Undeliverable, "NO_RECIPIENTS")
                : template is null ? (NotificationStatus.Undeliverable, "TEMPLATE_NOT_FOUND")
                : (NotificationStatus.Pending, (string?)null);
            var data = status == NotificationStatus.Pending && persistData
                ? _protector.Protect(BuildData(request).GetRawText()) : null;
            var notification = new Notification(request.Type, template?.Id, recipient, data,
                offset, request.Trigger, _clock.UtcNow, status, reason, persistData ? request.IdempotencyKey : null,
                resolvedRequestId, requesterUserId);
            db.Notifications.Add(notification);
            AppendAudit(_audit, db, notification, "NOTIFICATION_ENQUEUED", template?.Version);
            if (status == NotificationStatus.Suppressed)
                AppendAudit(_audit, db, notification, "NOTIFICATION_SUPPRESSED", template?.Version);
            if (status == NotificationStatus.Undeliverable)
                AppendAudit(_audit, db, notification, "NOTIFICATION_FAILED", template?.Version);
            result.Add(notification);
        }

        return result;
    }

    private JsonElement BuildData(NotificationRequest request)
    {
        if (request.Data.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Email template data must be a JSON object.", nameof(request));

        var data = JsonNode.Parse(request.Data.GetRawText())!.AsObject();
        data["baseUrl"] = _options.Value.BaseUrl(request.Type).TrimEnd('/');
        return JsonSerializer.SerializeToElement(data);
    }

    internal static NotificationResult Result(Notification notification) =>
        new(notification.Id, notification.Status, notification.Reason);

    private static async Task<NotificationsDbContext> JoinAsync(ModuleDbContext producer, CancellationToken cancellationToken)
    {
        var transaction = producer.Database.CurrentTransaction
            ?? throw new InvalidOperationException("Queueing and cancelling require the producer's database transaction.");
        var options = new DbContextOptionsBuilder<NotificationsDbContext>()
            .UseSqlServer(producer.Database.GetDbConnection()).Options;
        var db = new NotificationsDbContext(options);
        try
        {
            await db.Database.UseTransactionAsync(transaction.GetDbTransaction(), cancellationToken);
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    internal static void AppendAudit(IAuditWriter audit, NotificationsDbContext db, Notification notification,
        string action, int? templateVersion) =>
        audit.Append(db, new AuditChange(notification.Actor, action, "NOTIFICATION", notification.Id.ToString(),
            null, JsonSerializer.Serialize(new { Type = NotificationTypeCode.For(notification.Type), notification.TemplateId,
                TemplateVersion = templateVersion,
                Status = notification.Status.ToString(), notification.Reason, notification.Trigger,
                notification.ResolvedRequestId, notification.RequesterUserId }),
            notification.IpAddress, notification.CorrelationId));
}
