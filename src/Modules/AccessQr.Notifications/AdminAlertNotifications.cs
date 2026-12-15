using System.Globalization;
using System.Text.Json;
using AccessQr.Notifications.Domain;
using AccessQr.Notifications.Persistence;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Wolverine;

namespace AccessQr.Notifications;

public sealed record DirectoryDeactivation(Guid Id, Guid PersonId, string Name, string Email, DateTimeOffset DetectedAt);
public enum DirectoryBuildingRole { Principal, Secondary }
public sealed record DirectoryBuilding(string Code, string Name, DirectoryBuildingRole Role, bool PrincipalMissing);
public enum DirectoryApproverRole { Primary, Alternate }
public sealed record DirectoryProfile(string Name, DirectoryApproverRole Role);
public sealed record AbortedDirectoryRun(Guid Id, DateTimeOffset RunAt, int WouldRemove, int Tracked);

public sealed record VisitorQrFailure(Guid VisitorId, string Name, string? Reason, DateTimeOffset FailedAt);
public sealed record RequestQrFailures(string RequestNumber, string Host, DateTimeOffset StartsAt,
    DateTimeOffset EndsAt, int OffsetHours, IReadOnlyList<VisitorQrFailure> Visitors);

public sealed record HikCentralProfileSyncFailure(string SafeCode, string SafeSpanishMessage);
public sealed record HikCentralProfileSyncRun(Guid Id, DateTimeOffset RunAt, int New, int Updated, int Unchanged, int Deleted,
    HikCentralProfileSyncFailure? Failure = null);
public sealed record ManualProfileSync(string Email, int OffsetHours);

public sealed class AdminAlertNotifications(NotificationQueue queue, NotificationService notifications)
{
    public Task<IReadOnlyList<NotificationResult>> QueueBuildingAdministratorDisabledAsync(ModuleDbContext producer,
        IMessageContext messages, DirectoryDeactivation person, IReadOnlyList<DirectoryBuilding> buildings,
        NotificationTrigger trigger, CancellationToken cancellationToken = default) =>
        QueueDirectoryAsync(producer, messages, NotificationType.BUILDING_ADMIN_DISABLED_AD, person, null, new
        {
            person.Name, person.Email, detectedAt = person.DetectedAt.ToUniversalTime(),
            buildings = buildings.Select(building => new
            {
                building.Code, building.Name, building.PrincipalMissing,
                role = building.Role == DirectoryBuildingRole.Principal ? "Principal" : "Secundario"
            })
        }, trigger, cancellationToken);

    public Task<IReadOnlyList<NotificationResult>> QueueBuildingPrincipalMissingAsync(ModuleDbContext producer,
        IMessageContext messages, DirectoryDeactivation person, Guid buildingId, string buildingCode, string buildingName,
        NotificationTrigger trigger, CancellationToken cancellationToken = default) =>
        QueueDirectoryAsync(producer, messages, NotificationType.BUILDING_ADMIN_PRINCIPAL_MISSING, person, buildingId, new
        {
            person.Name, person.Email, detectedAt = person.DetectedAt.ToUniversalTime(), buildingCode, buildingName
        }, trigger, cancellationToken);

    public Task<IReadOnlyList<NotificationResult>> QueueApproverDisabledAsync(ModuleDbContext producer,
        IMessageContext messages, DirectoryDeactivation person, IReadOnlyList<DirectoryProfile> profiles,
        NotificationTrigger trigger, CancellationToken cancellationToken = default) =>
        QueueDirectoryAsync(producer, messages, NotificationType.APPROVER_DISABLED_AD, person, null, new
        {
            person.Name, person.Email, detectedAt = person.DetectedAt.ToUniversalTime(),
            profiles = profiles.Select(profile => new
            {
                profile.Name, role = profile.Role == DirectoryApproverRole.Primary ? "Titular" : "Suplente"
            })
        }, trigger, cancellationToken);

    public async Task<int> CancelPendingDirectoryAlertsAsync(ModuleDbContext producer, Guid personId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await NotificationService.JoinAsync(producer, cancellationToken);
        await NotificationQueue.LockAsync(db, DirectoryLock(personId), cancellationToken);
        var ids = await db.Notifications.Where(item => item.DirectoryPersonId == personId &&
                item.Status == NotificationStatus.Pending && item.SendingStartedAt == null)
            .Select(item => item.Id).ToListAsync(cancellationToken);
        var changed = 0;
        foreach (var id in ids)
            if (await notifications.CancelAsync(db, id, cancellationToken))
                changed++;
        return changed;
    }

    public Task<IReadOnlyList<NotificationResult>> QueueDirectoryRunAbortedAsync(ModuleDbContext producer,
        IMessageContext messages, AbortedDirectoryRun run, NotificationTrigger trigger,
        CancellationToken cancellationToken = default) =>
        QueueRunAsync(producer, messages, NotificationType.DIRECTORY_RUN_ABORTED, run.Id,
            new { runAt = run.RunAt.ToUniversalTime(), run.WouldRemove, run.Tracked }, trigger, null, cancellationToken);

    public async Task<IReadOnlyList<NotificationResult>> QueueQrGenerationFailedAsync(ModuleDbContext producer,
        IMessageContext messages, RequestQrFailures failures, NotificationTrigger trigger,
        CancellationToken cancellationToken = default)
    {
        if (failures.Visitors.Count == 0)
            return [];

        await using var db = await NotificationService.JoinAsync(producer, cancellationToken);
        var firstFailures = new List<VisitorQrFailure>();
        foreach (var visitor in failures.Visitors.DistinctBy(item => item.VisitorId).OrderBy(item => item.VisitorId))
        {
            var key = $"qr-failure:{visitor.VisitorId:D}";
            await NotificationQueue.LockAsync(db, key, cancellationToken);
            if (await ClaimAsync(db, key, cancellationToken))
                firstFailures.Add(visitor);
        }
        if (firstFailures.Count == 0)
            return [];

        var offset = TimeSpan.FromHours(failures.OffsetHours);
        var start = failures.StartsAt.ToOffset(offset);
        var end = failures.EndsAt.ToOffset(offset);
        var endFormat = start.Date == end.Date ? "HH:mm" : "dd/MM/yyyy HH:mm";
        return await QueueAsync(db, producer, messages, NotificationType.QR_GENERATION_FAILED, new
        {
            failures.RequestNumber, failures.Host,
            startsAt = failures.StartsAt.ToUniversalTime(), endsAt = failures.EndsAt.ToUniversalTime(),
            visit = $"{start.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)}–{end.ToString(endFormat, CultureInfo.InvariantCulture)}",
            count = firstFailures.Count,
            visitors = firstFailures.Select(visitor => new
            {
                visitor.Name, reason = string.IsNullOrWhiteSpace(visitor.Reason) ? null : visitor.Reason,
                failedAt = visitor.FailedAt.ToUniversalTime()
            })
        }, trigger, failures.OffsetHours, null, cancellationToken);
    }

    public Task<IReadOnlyList<NotificationResult>> QueueHikCentralProfileSyncResultAsync(ModuleDbContext producer,
        IMessageContext messages, HikCentralProfileSyncRun run, NotificationTrigger trigger, ManualProfileSync? manual = null,
        CancellationToken cancellationToken = default) =>
        QueueRunAsync(producer, messages, NotificationType.HIKCENTRAL_PROFILE_SYNC_RESULT, run.Id, new
        {
            runAt = run.RunAt.ToUniversalTime(), origin = manual is null ? "Programada" : $"Manual ({manual.Email})",
            succeeded = run.Failure is null, failed = run.Failure is not null,
            run.New, run.Updated, run.Unchanged, run.Deleted,
            errorCode = run.Failure?.SafeCode, errorMessage = run.Failure?.SafeSpanishMessage
        }, trigger, manual?.OffsetHours, cancellationToken);

    private async Task<IReadOnlyList<NotificationResult>> QueueDirectoryAsync<T>(ModuleDbContext producer,
        IMessageContext messages, NotificationType type, DirectoryDeactivation person, Guid? buildingId, T data,
        NotificationTrigger trigger, CancellationToken cancellationToken)
    {
        await using var db = await NotificationService.JoinAsync(producer, cancellationToken);
        await NotificationQueue.LockAsync(db, DirectoryLock(person.PersonId), cancellationToken);
        var key = $"{type}:{person.PersonId:D}:{person.Id:D}:{buildingId:D}";
        return await ClaimAsync(db, key, cancellationToken)
            ? await QueueAsync(db, producer, messages, type, data, trigger, null, person.PersonId, cancellationToken)
            : [];
    }

    private async Task<IReadOnlyList<NotificationResult>> QueueRunAsync<T>(ModuleDbContext producer,
        IMessageContext messages, NotificationType type, Guid runId, T data, NotificationTrigger trigger, int? offsetHours,
        CancellationToken cancellationToken)
    {
        await using var db = await NotificationService.JoinAsync(producer, cancellationToken);
        var key = $"{type}:{runId:D}";
        await NotificationQueue.LockAsync(db, key, cancellationToken);
        return await ClaimAsync(db, key, cancellationToken)
            ? await QueueAsync(db, producer, messages, type, data, trigger, offsetHours, null, cancellationToken)
            : [];
    }

    private Task<IReadOnlyList<NotificationResult>> QueueAsync<T>(NotificationsDbContext db, ModuleDbContext producer,
        IMessageContext messages, NotificationType type, T data, NotificationTrigger trigger, int? offsetHours,
        Guid? personId, CancellationToken cancellationToken) =>
        queue.EnqueueAsync(db, producer, messages, new NotificationRequest(type, NotificationRecipient.SystemAdministrators,
            JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web), trigger, offsetHours), cancellationToken,
            directoryPersonId: personId);

    private static async Task<bool> ClaimAsync(NotificationsDbContext db, string key, CancellationToken cancellationToken)
    {
        if (await db.AdminAlertClaims.AnyAsync(item => item.Key == key, cancellationToken))
            return false;
        db.AdminAlertClaims.Add(new AdminAlertClaim(key));
        return true;
    }

    private static string DirectoryLock(Guid personId) => $"directory-person:{personId:D}";
}
