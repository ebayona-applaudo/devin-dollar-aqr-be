using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Errors;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AccessQr.IdentityAccess.Permissions;

public sealed record EffectivePermissions(Guid UserId, IReadOnlyList<PermissionRole> Roles,
    IReadOnlyList<string> Permissions, IReadOnlyList<EffectiveModule> Modules, bool HasHierarchicalProtection)
{
    public PermissionCacheInfo Cache { get; init; } = null!;
    public DateTimeOffset GeneratedAt { get; init; }
}

public sealed record PermissionRole(Guid Id, string Name);
public sealed record EffectiveModule(string Code, string Name, IReadOnlyList<string> Actions);
public sealed record PermissionCacheInfo(DateTimeOffset ExpiresAt, int TtlSeconds);

public sealed class GetEffectivePermissions(IdentityAccessDbContext db, PermissionCache cache,
    ILogger<GetEffectivePermissions> logger)
{
    public async Task<EffectivePermissions> HandleAsync(string? subject, string? email, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(email))
            throw new UnauthenticatedException();

        try
        {
            var users = db.Users.AsNoTracking().Select(u => new { u.Id, u.KeycloakId, u.Email, u.Status });
            var normalizedEmail = email.Trim();
            var user = await users.SingleOrDefaultAsync(u => u.KeycloakId == subject, cancellationToken)
                ?? await users.SingleOrDefaultAsync(u => u.KeycloakId == null && u.Email == normalizedEmail, cancellationToken);
            if (user is null)
                throw new UnauthenticatedException();

            var snapshot = await cache.GetAsync(user.Id, () => LoadAsync(user.Id, cancellationToken), cancellationToken);
            return user.Status == UserStatus.Active ? snapshot : snapshot with
            {
                Roles = [], Permissions = [], Modules = [], HasHierarchicalProtection = false
            };
        }
        catch (Exception exception) when (exception is SqlException || exception.InnerException is SqlException)
        {
            logger.LogError(exception, "Permission user resolution failed because the database is unavailable.");
            throw new ServiceUnavailableException("USER_RESOLUTION_UNAVAILABLE");
        }
    }

    private async Task<EffectivePermissions> LoadAsync(Guid userId, CancellationToken cancellationToken)
    {
        var activeRoles =
            from user in db.Users.AsNoTracking()
            where user.Id == userId && user.Status == UserStatus.Active
            from link in user.Roles
            join role in db.BackofficeRoles on link.RoleId equals role.Id
            where role.Status == RoleStatus.Active
            select role;

        var roles = await activeRoles.OrderBy(role => role.Name)
            .Select(role => new { role.Id, role.Name, role.IsProtected }).ToListAsync(cancellationToken);
        var roleIds = roles.Select(role => role.Id).ToArray();
        var granted = await db.Permissions.AsNoTracking()
            .Where(permission => db.RolePermissions.Any(grant =>
                grant.PermissionId == permission.Id && roleIds.Contains(grant.RoleId)))
            .OrderBy(permission => permission.Module.Order).ThenBy(permission => permission.Order)
            .Select(permission => new
            {
                permission.Module.Code, permission.Module.Name, permission.Action, permission.RequiredAction
            })
            .ToListAsync(cancellationToken);
        var actions = granted.Select(permission => (permission.Code, permission.Action)).ToHashSet();
        var effective = granted.Where(permission => permission.RequiredAction is null ||
            actions.Contains((permission.Code, permission.RequiredAction))).ToArray();
        return new EffectivePermissions(userId, roles.Select(role => new PermissionRole(role.Id, role.Name)).ToArray(),
            effective.Select(permission => $"{permission.Code}:{permission.Action}").ToArray(),
            effective.GroupBy(permission => (permission.Code, permission.Name))
                .Select(group => new EffectiveModule(group.Key.Code, group.Key.Name,
                    group.Select(permission => permission.Action).ToArray())).ToArray(),
            roles.Any(role => role.IsProtected));
    }
}
