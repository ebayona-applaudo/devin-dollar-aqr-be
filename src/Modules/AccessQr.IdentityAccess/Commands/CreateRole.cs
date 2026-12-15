using System.Globalization;
using System.Text.Json;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using FluentValidation.Results;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.IdentityAccess.Commands;

public sealed record CreateRoleRequest(string? Name, string? Description, Guid[]? PermissionIds);

public sealed record CreatedRole(Guid Id, string Name, string Description, string Status, DateTimeOffset? ArchivedAt,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int Version, bool HierarchicalProtection, Guid[] PermissionIds);

public static class CreateRole
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<CreatedRole> ExecuteAsync(CreateRoleRequest request, Guid actor, string? ipAddress,
        string correlationId, IdentityAccessDbContext db, IAuditWriter audit, IUtcClock clock, CancellationToken cancellationToken)
    {
        var name = request.Name?.Trim() ?? "";
        var description = request.Description?.Trim() ?? "";
        var permissionIds = request.PermissionIds?.Distinct().ToArray() ?? [];
        var english = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en";
        var required = english ? "This field is required" : "Este campo es requerido";
        var errors = new List<ValidationFailure>();
        if (name.Length == 0)
            errors.Add(new("name", required));
        else if (name.Length > 100)
            errors.Add(new("name", english ? "Enter at most 100 characters" : "Ingresa un máximo de 100 caracteres"));
        if (description.Length == 0)
            errors.Add(new("description", required));
        else if (description.Length > 500)
            errors.Add(new("description", english ? "Enter at most 500 characters" : "Ingresa un máximo de 500 caracteres"));
        if (permissionIds.Length == 0)
            errors.Add(new("permissionIds", english ? "Select at least one permission" : "Seleccione al menos un permiso"));
        if (errors.Count > 0)
            throw new ListValidationException(errors);

        var permissions = await db.Permissions.AsNoTracking().Where(permission => permissionIds.Contains(permission.Id))
            .Select(permission => permission.Module.Code + ":" + permission.Action)
            .ToArrayAsync(cancellationToken);
        if (permissions.Length != permissionIds.Length)
            throw ListParameters.Invalid("permissionIds", english
                ? "Select permissions from the catalog" : "Seleccione permisos del catálogo");

        var role = new BackofficeRole(name, description, RoleStatus.Active, false, clock.UtcNow);
        db.BackofficeRoles.Add(role);
        db.RolePermissions.AddRange(permissionIds.Select(id => new RolePermission(role.Id, id)));
        audit.Append(db, new AuditChange(actor.ToString(), "ROLE_CREATED", nameof(BackofficeRole), role.Id.ToString(), null,
            JsonSerializer.Serialize(new { role.Name, role.Description, PermissionCodes = permissions.Order(StringComparer.Ordinal) }, Json),
            ipAddress, correlationId));

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is SqlException { Number: 2601 or 2627 } sql
            && sql.Message.Contains("IX_BackofficeRoles_Name", StringComparison.Ordinal))
        {
            throw ListParameters.Invalid("name", english
                ? $"The role name '{name}' already exists. Please enter a different name"
                : $"El nombre de rol '{name}' ya existe. Por favor ingresa otro nombre");
        }

        return new(role.Id, role.Name, role.Description, "ACTIVE", role.ArchivedAt, role.CreatedAt, role.UpdatedAt,
            role.Version, role.IsProtected, permissionIds);
    }
}
