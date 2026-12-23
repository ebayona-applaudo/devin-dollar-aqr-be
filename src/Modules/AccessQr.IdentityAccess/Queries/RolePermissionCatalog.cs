using AccessQr.IdentityAccess.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.IdentityAccess.Queries;

public sealed record RolePermissionCatalog(RolePermissionModule[] Modules)
{
    public static async Task<RolePermissionCatalog> ReadAsync(IdentityAccessDbContext db, CancellationToken cancellationToken)
    {
        var codes = new[] { "ROLES_ADMINISTRATION", "USERS_ADMINISTRATION", "BUILDING_ADMINS_ADMINISTRATION",
            "VISIT_FORM_CONFIGURATION", "HISTORY", "CATALOGS" };
        var rows = await db.Permissions.AsNoTracking().OrderBy(permission => permission.Order)
            .Select(permission => new
            {
                permission.Module.Code, permission.Module.Name, permission.Id, permission.Action,
                permission.Label, permission.Description, permission.RequiredAction, permission.Group
            })
            .ToArrayAsync(cancellationToken);
        return new(rows.GroupBy(row => (row.Code, row.Name))
            .OrderBy(module => Array.IndexOf(codes, module.Key.Code) is -1 ? int.MaxValue : Array.IndexOf(codes, module.Key.Code))
            .ThenBy(module => module.Key.Code, StringComparer.Ordinal)
            .Select(module => new RolePermissionModule(module.Key.Code, module.Key.Name,
                module.Select(row => new RolePermissionAction(row.Id, $"{row.Code}:{row.Action}", row.Label, row.Description,
                    row.RequiredAction is { } required ? $"{row.Code}:{required}" : null, row.Group)).ToArray()))
            .ToArray());
    }
}

public sealed record RolePermissionModule(string Code, string Name, RolePermissionAction[] Actions);

public sealed record RolePermissionAction(Guid Id, string Code, string Label, string Description,
    string? RequiredPermissionCode, string? Group);
