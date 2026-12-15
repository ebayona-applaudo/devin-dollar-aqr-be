using AccessQr.IdentityAccess.Persistence;
using AccessQr.IdentityAccess.Roles;
using AccessQr.SharedKernel.Audit;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.IdentityAccess.Queries;

public sealed class LoginHistoryRoleNames(IdentityAccessDbContext db) : ILoginHistoryRoleNames
{
    private static readonly string[] WebAppRoles =
    [
        WebAppRoleNames.BuildingAdmin, WebAppRoleNames.TenantAdmin, WebAppRoleNames.Host,
        WebAppRoleNames.DollarcityHost, WebAppRoleNames.Approver
    ];

    public async Task<IReadOnlyList<string>> GetCurrentNamesAsync(CancellationToken cancellationToken = default)
    {
        var backofficeRoles = await db.BackofficeRoles.AsNoTracking().Select(role => role.Name)
            .ToArrayAsync(cancellationToken);
        return [.. backofficeRoles, .. WebAppRoles];
    }
}
