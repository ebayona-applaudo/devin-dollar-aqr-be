using AccessQr.Notifications;
using Wolverine;

namespace AccessQr.IntegrationTests;

public sealed record QueueTestNotification(NotificationRequest Request, bool RollBack = false, bool Cancel = false);

public static class QueueTestNotificationHandler
{
    public static async Task<Guid[]> Handle(QueueTestNotification command, SampleDbContext db, NotificationService notifications,
        IMessageContext messages, CancellationToken cancellationToken)
    {
        db.Entities.Add(new SampleEntity { Id = Guid.NewGuid(), Name = "Notification test" });
        var queued = await notifications.EnqueueAsync(db, messages, command.Request, cancellationToken);
        if (command.Cancel && !await notifications.CancelAsync(db, queued.Single().Id, cancellationToken))
            throw new InvalidOperationException("Could not cancel the pending notification.");

        await db.SaveChangesAsync(cancellationToken);
        if (command.RollBack)
            throw new InvalidOperationException("The notification test business change should roll back.");

        return queued.Select(item => item.Id).ToArray();
    }
}
