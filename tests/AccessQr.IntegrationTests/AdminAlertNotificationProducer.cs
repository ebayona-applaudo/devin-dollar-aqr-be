using AccessQr.Notifications;
using Wolverine;

namespace AccessQr.IntegrationTests;

public sealed record QueueTestAdminAlert(DirectoryDeactivation? Person = null, AbortedDirectoryRun? Abort = null,
    RequestQrFailures? Qr = null, HikCentralProfileSyncRun? Sync = null, ManualProfileSync? Manual = null,
    bool RollBack = false);

public static class QueueTestAdminAlertHandler
{
    public static async Task<Guid[]> Handle(QueueTestAdminAlert command, SampleDbContext db,
        AdminAlertNotifications alerts, IMessageContext messages, CancellationToken cancellationToken)
    {
        var trigger = new NotificationTrigger("system", "test-run", "admin-alert-test");
        List<NotificationResult> results = [];
        if (command.Person is { } person)
        {
            var buildings = new DirectoryBuilding[]
            {
                new("ED-001", "Centro", DirectoryBuildingRole.Principal, true),
                new("ED-002", "Norte", DirectoryBuildingRole.Secondary, false),
                new("ED-003", "Oeste", DirectoryBuildingRole.Principal, true)
            };
            results.AddRange(await alerts.QueueBuildingAdministratorDisabledAsync(db, messages, person,
                buildings, trigger, cancellationToken));
            results.AddRange(await alerts.QueueBuildingPrincipalMissingAsync(db, messages, person,
                person.PersonId, "ED-001", "Centro", trigger, cancellationToken));
            results.AddRange(await alerts.QueueBuildingPrincipalMissingAsync(db, messages, person,
                person.Id, "ED-003", "Oeste", trigger, cancellationToken));
            results.AddRange(await alerts.QueueApproverDisabledAsync(db, messages, person,
                [new("P1", DirectoryApproverRole.Primary), new("P2", DirectoryApproverRole.Alternate)], trigger,
                cancellationToken));
        }
        if (command.Abort is { } abort)
            results.AddRange(await alerts.QueueDirectoryRunAbortedAsync(db, messages, abort, trigger, cancellationToken));
        if (command.Qr is { } qr)
            results.AddRange(await alerts.QueueQrGenerationFailedAsync(db, messages, qr, trigger, cancellationToken));
        if (command.Sync is { } sync)
            results.AddRange(await alerts.QueueHikCentralProfileSyncResultAsync(db, messages, sync, trigger,
                command.Manual, cancellationToken));
        if (command.RollBack)
            throw new InvalidOperationException("The producer rolled back.");
        return results.Select(item => item.Id).ToArray();
    }
}

public sealed record CancelTestDirectoryAlerts(Guid PersonId);

public static class CancelTestDirectoryAlertsHandler
{
    public static Task<int> Handle(CancelTestDirectoryAlerts command, SampleDbContext db, AdminAlertNotifications alerts,
        CancellationToken cancellationToken) =>
        alerts.CancelPendingDirectoryAlertsAsync(db, command.PersonId, cancellationToken);
}
