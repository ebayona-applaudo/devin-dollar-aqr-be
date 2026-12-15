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

public sealed record QueueTestPasswordEmail(PasswordEmailRecipient Recipient, DateTimeOffset Timestamp,
    int? OffsetHours = null, bool Reset = true, bool RollBack = false)
{
    public const string ResetLink = "https://web.example.test/reset?code=mailpit-fixture&source=recovery";
}

public static class QueueTestPasswordEmailHandler
{
    public static async Task<PasswordEmailQueueResult> Handle(QueueTestPasswordEmail command, SampleDbContext db,
        NotificationService notifications, IMessageContext messages, CancellationToken cancellationToken)
    {
        db.Entities.Add(new SampleEntity { Id = Guid.NewGuid(), Name = "Password notification test" });
        var trigger = new NotificationTrigger("test-operator", "test-password-event", "test-password-correlation");
        var result = command.Reset
            ? await notifications.EnqueuePasswordResetAsync(db, messages, command.Recipient,
                QueueTestPasswordEmail.ResetLink, command.Timestamp, trigger, command.OffsetHours ?? -6, cancellationToken)
            : await notifications.EnqueuePasswordChangedAsync(db, messages, command.Recipient, command.Timestamp,
                trigger, command.OffsetHours, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        if (command.RollBack)
            throw new InvalidOperationException("The password notification test should roll back.");
        return result;
    }
}

public sealed record QueueTestRequestResolution(RequestResolution Resolution, bool RollBack = false);

public static class QueueTestRequestResolutionHandler
{
    public static async Task<NotificationResult> Handle(QueueTestRequestResolution command, SampleDbContext db,
        NotificationService notifications, IMessageContext messages, CancellationToken cancellationToken)
    {
        db.Entities.Add(new SampleEntity { Id = Guid.CreateVersion7(), Name = command.Resolution.Status.ToString() });
        await db.SaveChangesAsync(cancellationToken);
        var trigger = new NotificationTrigger("approver", "request resolved", "decision-test");
        var queued = await notifications.EnqueueRequestResolvedAsync(db, messages, command.Resolution, trigger, cancellationToken);

        if (command.RollBack)
            throw new InvalidOperationException("The test decision should roll back.");

        return queued;
    }
}
