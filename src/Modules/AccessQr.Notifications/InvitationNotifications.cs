using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessQr.SharedKernel.Persistence;
using Wolverine;

namespace AccessQr.Notifications;

public sealed record InvitationBuilding(string Code, string Name, string Type);

public sealed class InvitationNotifications(NotificationService notifications)
{
    public Task<IReadOnlyList<NotificationResult>> QueueBuildingAdministratorAsync(ModuleDbContext producer,
        IMessageContext messages, Guid userId, string recipientEmail, string firstName, string lastName, string link,
        DateTimeOffset expiresAtUtc, int? offsetHours, NotificationTrigger trigger, IReadOnlyList<InvitationBuilding> buildings,
        CancellationToken cancellationToken = default) =>
        QueueAsync(producer, messages, NotificationType.BuildingAdministratorInvitation, userId, recipientEmail, link,
            JsonSerializer.SerializeToElement(new
            {
                firstName, lastName, recipientEmail, link, expiresAt = expiresAtUtc.ToUniversalTime().ToString("O"),
                hasBuildings = buildings.Count > 0, noBuildings = buildings.Count == 0, buildings
            }), offsetHours, trigger, cancellationToken);

    public Task<IReadOnlyList<NotificationResult>> QueueTenantAdministratorAsync(ModuleDbContext producer,
        IMessageContext messages, Guid userId, string recipientEmail, string firstName, string lastName, string link,
        DateTimeOffset expiresAtUtc, int? offsetHours, NotificationTrigger trigger, string tenantCode,
        string companyName, string buildingName, CancellationToken cancellationToken = default) =>
        QueueAsync(producer, messages, NotificationType.TenantAdministratorInvitation, userId, recipientEmail, link,
            JsonSerializer.SerializeToElement(new
            {
                firstName, lastName, recipientEmail, link, expiresAt = expiresAtUtc.ToUniversalTime().ToString("O"),
                tenantCode, companyName, buildingName
            }), offsetHours, trigger, cancellationToken);

    public Task<IReadOnlyList<NotificationResult>> QueueExternalHostAsync(ModuleDbContext producer,
        IMessageContext messages, Guid userId, string recipientEmail, string firstName, string lastName, string link,
        DateTimeOffset expiresAtUtc, int? offsetHours, NotificationTrigger trigger, string companyName,
        CancellationToken cancellationToken = default) =>
        QueueAsync(producer, messages, NotificationType.ExternalHostInvitation, userId, recipientEmail, link,
            JsonSerializer.SerializeToElement(new
            {
                firstName, lastName, recipientEmail, link, expiresAt = expiresAtUtc.ToUniversalTime().ToString("O"),
                companyName
            }), offsetHours, trigger, cancellationToken);

    private Task<IReadOnlyList<NotificationResult>> QueueAsync(ModuleDbContext producer, IMessageContext messages,
        NotificationType type, Guid userId, string recipientEmail, string link, JsonElement data, int? offsetHours,
        NotificationTrigger trigger, CancellationToken cancellationToken)
    {
        var linkHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(link)));
        var key = $"{NotificationTypeCode.For(type)}:{userId:D}:{linkHash}";
        return notifications.EnqueueAsync(producer, messages,
            new NotificationRequest(type, NotificationRecipient.Email(recipientEmail), data, trigger, offsetHours, key),
            cancellationToken);
    }
}
