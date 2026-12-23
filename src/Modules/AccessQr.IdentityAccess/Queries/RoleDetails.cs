using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Errors;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.IdentityAccess.Queries;

public sealed record RoleDetails(Guid Id, string Name, string Description, string Status, DateTimeOffset? ArchivedAt,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int Version, bool HierarchicalProtection, Guid[] PermissionIds)
{
    internal const string NotFoundCode = "ROLE_NOT_FOUND";

    public static async Task<RoleDetails> ReadAsync(Guid id, IdentityAccessDbContext db, CancellationToken cancellationToken)
    {
        var result = await db.BackofficeRoles.AsNoTracking()
            .Where(role => role.Id == id)
            .Select(role => new
            {
                Role = role,
                PermissionIds = db.RolePermissions.Where(grant => grant.RoleId == role.Id)
                    .Select(grant => grant.PermissionId).ToArray()
            })
            .SingleOrDefaultAsync(cancellationToken) ?? throw new ResourceNotFoundException(NotFoundCode);
        return From(result.Role, result.PermissionIds);
    }

    internal static RoleDetails From(BackofficeRole role, Guid[] permissionIds) =>
        new(role.Id, role.Name, role.Description, role.Status == RoleStatus.Active ? "ACTIVE" : "INACTIVE",
            role.ArchivedAt?.ToUniversalTime(), role.CreatedAt.ToUniversalTime(), role.UpdatedAt.ToUniversalTime(),
            role.Version, role.IsProtected, permissionIds);
}
