using AccessQr.Notifications;
using Wolverine;

namespace AccessQr.IntegrationTests;

public sealed record QueueTestInvitation(NotificationType Type, Guid UserId, string Recipient, string Link, bool RollBack = false);

public static class QueueTestInvitationHandler
{
    public static async Task<Guid> Handle(QueueTestInvitation command, SampleDbContext db,
        InvitationNotifications invitations, IMessageContext messages, CancellationToken cancellationToken)
    {
        var expiry = new DateTimeOffset(2026, 12, 17, 3, 30, 0, TimeSpan.Zero);
        var trigger = new NotificationTrigger("operator", "invitation-test", "invitation-test");
        var queued = command.Type switch
        {
            NotificationType.BuildingAdministratorInvitation => await invitations.QueueBuildingAdministratorAsync(db,
                messages, command.UserId, command.Recipient, "Beatriz", "Hernández", command.Link, expiry, -6, trigger,
                [new("ED-001", "Centro", "Principal")], cancellationToken),
            NotificationType.TenantAdministratorInvitation => await invitations.QueueTenantAdministratorAsync(db,
                messages, command.UserId, command.Recipient, "Ana", "Pérez", command.Link, expiry, -6, trigger,
                "TNT-001", "Paz y Sol", "Centro", cancellationToken),
            NotificationType.ExternalHostInvitation => await invitations.QueueExternalHostAsync(db,
                messages, command.UserId, command.Recipient, "Ana", "Pérez", command.Link, expiry, -6, trigger,
                "Paz y Sol", cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(command))
        };

        db.Entities.Add(new SampleEntity { Id = Guid.NewGuid(), Name = "Invitation test" });
        await db.SaveChangesAsync(cancellationToken);
        if (command.RollBack)
            throw new InvalidOperationException("The invitation test business change should roll back.");

        return queued.Single().Id;
    }
}
