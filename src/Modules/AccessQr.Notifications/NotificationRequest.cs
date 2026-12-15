using System.Text.Json;
using AccessQr.SharedKernel.Persistence;

namespace AccessQr.Notifications;

public sealed record NotificationTrigger(string Actor, string Event, string CorrelationId, string? IpAddress = null);

public sealed record NotificationRequest(NotificationType Type, NotificationRecipient Recipient, JsonElement Data,
    NotificationTrigger Trigger, int? OffsetHours = null, string? IdempotencyKey = null);

public sealed class NotificationRecipient
{
    private NotificationRecipient(IReadOnlyList<string>? addresses) => Addresses = addresses;

    public string? Address => Addresses is { Count: 1 } ? Addresses[0] : null;
    public IReadOnlyList<string>? Addresses { get; }
    public static NotificationRecipient SystemAdministrators { get; } = new(null);
    public static NotificationRecipient Email(string address) => Emails([address]);
    public static NotificationRecipient Emails(IEnumerable<string> addresses) => new(addresses.ToArray());
}

public sealed record SystemAdministratorRecipient(string Email, string GivenName);

public interface ISystemAdministratorRecipients
{
    Task<IReadOnlyList<SystemAdministratorRecipient>> ResolveAsync(ModuleDbContext producer,
        CancellationToken cancellationToken);
}

public sealed record NotificationResult(Guid Id, NotificationStatus Status, string? Reason);

public sealed record PasswordEmailRecipient(Guid UserId, string Email, string FirstName, string LastName);

public sealed record PasswordEmailQueueResult(bool IsEligible, NotificationResult? Notification);

public sealed record InlineQrImage(ReadOnlyMemory<byte> Png, string ContentId, string FileName);
