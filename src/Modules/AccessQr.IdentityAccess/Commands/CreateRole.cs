using System.Text.Json;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.IdentityAccess.Queries;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.IdentityAccess.Commands;

public sealed record CreateRoleRequest(string? Name, string? Description, Guid[]? PermissionIds);

public static class CreateRole
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<RoleDetails> ExecuteAsync(CreateRoleRequest request, Guid actor, string? ipAddress,
        string correlationId, IdentityAccessDbContext db, IAuditWriter audit, IUtcClock clock, CancellationToken cancellationToken)
    {
        var (name, description, permissionIds) = RoleInput.Validate(request.Name, request.Description, request.PermissionIds);
        var permissions = await RoleInput.ReadPermissionCodesAsync(permissionIds, db, cancellationToken);

        var role = new BackofficeRole(name, description, RoleStatus.Active, false, clock.UtcNow);
        db.BackofficeRoles.Add(role);
        db.RolePermissions.AddRange(permissionIds.Select(id => new RolePermission(role.Id, id)));
        audit.Append(db, new AuditChange(actor.ToString(), "ROLE_CREATED", nameof(BackofficeRole), role.Id.ToString(), null,
            JsonSerializer.Serialize(new { role.Name, role.Description, PermissionCodes = permissions.Values.Order(StringComparer.Ordinal) }, Json),
            ipAddress, correlationId));

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (RoleInput.IsDuplicateName(exception))
        {
            throw ListParameters.Invalid("name", RoleInput.English
                ? $"The role name '{name}' already exists. Please enter a different name"
                : $"El nombre de rol '{name}' ya existe. Por favor ingresa otro nombre");
        }

        return RoleDetails.From(role, permissionIds);
    }
}
