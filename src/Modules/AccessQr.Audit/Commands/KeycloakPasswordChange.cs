using System.Text.Json;
using AccessQr.Audit.Persistence;
using AccessQr.Notifications;
using AccessQr.SharedKernel.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolverine.EntityFrameworkCore;

namespace AccessQr.Audit.Commands;

public sealed record KeycloakPasswordChange(
    string CorrelationId, string Subject, DateTimeOffset OccurredAtUtc, string? IpAddress, bool Succeeded, string? Error)
{
    private const string Action = "Cambio de contraseña";

    public static readonly string[] TrackedEventTypes = ["UPDATE_PASSWORD", "UPDATE_PASSWORD_ERROR"];

    public static KeycloakPasswordChange? Map(KeycloakAdminEvent ev, string targetClientId)
    {
        if (ev.ClientId != targetClientId || ev.Type is not ("UPDATE_PASSWORD" or "UPDATE_PASSWORD_ERROR")
            || string.IsNullOrWhiteSpace(ev.Id) || string.IsNullOrWhiteSpace(ev.UserId))
            return null;

        return new($"keycloak-password:{ev.Id}", ev.UserId, DateTimeOffset.FromUnixTimeMilliseconds(ev.Time),
            ev.IpAddress, ev.Type == "UPDATE_PASSWORD", ev.Error);
    }

    internal async Task<bool> RecordAsync(IServiceProvider services, ILoginEventUserLookup userLookup,
        Func<string, Task<KeycloakEventUser?>> findKeycloakUser, ILogger logger, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<AuditDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource={CorrelationId}, @LockMode='Exclusive',
                @LockOwner='Transaction', @LockTimeout=15000;
            IF @result < 0 THROW 50001, 'Keycloak password event lock unavailable.', 1;
            """, cancellationToken);
        if (await db.Set<AuditRecord>().AnyAsync(record =>
            record.Action == Action && record.CorrelationId == CorrelationId, cancellationToken))
            return true;

        var keycloakUser = await findKeycloakUser(Subject);
        var user = await userLookup.FindAsync(Subject, keycloakUser?.Email, cancellationToken);
        var entityId = user?.UserId.ToString() ?? Subject;
        var email = keycloakUser?.Email ?? user?.Email;
        var auditRecorded = false;
        try
        {
            services.GetRequiredService<IAuditWriter>().Append(db, new AuditChange(entityId, Action,
                "User", entityId, null, JsonSerializer.Serialize(new
                {
                    userId = entityId,
                    email,
                    purpose = "EXPIRY",
                    result = Succeeded ? "SUCCESS" : "FAILED",
                    reason = Error,
                    browser = "Desconocido"
                }), IpAddress, CorrelationId) { OccurredAtUtc = OccurredAtUtc });
            await db.SaveChangesAsync(cancellationToken);
            auditRecorded = true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            foreach (var pending in db.ChangeTracker.Entries<AuditRecord>().Where(item => item.State == EntityState.Added))
                pending.State = EntityState.Detached;
            logger.LogError("Password expiry audit failed for event {CorrelationId}: {FailureType}.",
                CorrelationId, exception.GetType().Name);
        }

        var userId = user?.UserId ?? (Guid.TryParse(Subject, out var subjectId) ? subjectId : (Guid?)null);
        if (Succeeded && userId is Guid recipientId && !string.IsNullOrWhiteSpace(email)
            && !await db.Set<AuditRecord>().AnyAsync(record => record.Action == "NOTIFICATION_ENQUEUED"
                && record.CorrelationId == CorrelationId, cancellationToken))
        {
            var outbox = services.GetRequiredService<IDbContextOutbox>();
            outbox.Enroll(db);
            await services.GetRequiredService<NotificationService>().EnqueuePasswordChangedAsync(db, outbox,
                new(recipientId, email, keycloakUser?.FirstName ?? "", keycloakUser?.LastName ?? ""), OccurredAtUtc,
                new(AuditChange.SystemActor, "PASSWORD_CHANGED", CorrelationId, IpAddress),
                cancellationToken: cancellationToken);
            await outbox.SaveChangesAndFlushMessagesAsync(cancellationToken);
        }
        else
        {
            await transaction.CommitAsync(cancellationToken);
        }
        return auditRecorded;
    }
}
