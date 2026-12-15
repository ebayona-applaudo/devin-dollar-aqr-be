using AccessQr.Catalogs.Domain;

namespace AccessQr.Catalogs.Commands;

public sealed record ApproverAssigned(Guid ProfileId, Guid UserId, string Email, ApproverRole Role, string CorrelationId);
public sealed record ApproverRevoked(Guid ProfileId, Guid UserId, string Email, ApproverRole Role, string CorrelationId);

public static class ClearReactivatedProfileApprovers
{
    internal static Task ApplyAsync(HikCentralProfileReactivated message, Persistence.CatalogsDbContext db,
        CancellationToken cancellationToken) => db.ClearProfileApproversAsync(message.ProfileId, cancellationToken);
}
