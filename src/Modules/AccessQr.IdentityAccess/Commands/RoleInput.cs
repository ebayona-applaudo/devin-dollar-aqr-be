using System.Globalization;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Persistence;
using FluentValidation.Results;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.IdentityAccess.Commands;

internal static class RoleInput
{
    internal static bool English => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en";

    internal static (string Name, string Description, Guid[] PermissionIds) Validate(
        string? inputName, string? inputDescription, Guid[]? inputPermissionIds)
    {
        var name = inputName?.Trim() ?? "";
        var description = inputDescription?.Trim() ?? "";
        var permissionIds = inputPermissionIds?.Distinct().ToArray() ?? [];
        var english = English;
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
        return (name, description, permissionIds);
    }

    internal static async Task<Dictionary<Guid, string>> ReadPermissionCodesAsync(Guid[] permissionIds,
        IdentityAccessDbContext db, CancellationToken cancellationToken)
    {
        var permissions = await db.Permissions.AsNoTracking().Where(permission => permissionIds.Contains(permission.Id))
            .Select(permission => new { permission.Id, Code = permission.Module.Code + ":" + permission.Action })
            .ToDictionaryAsync(permission => permission.Id, permission => permission.Code, cancellationToken);
        if (permissions.Count != permissionIds.Length)
            throw ListParameters.Invalid("permissionIds", English
                ? "Select permissions from the catalog" : "Seleccione permisos del catálogo");
        return permissions;
    }

    internal static bool IsDuplicateName(DbUpdateException exception) =>
        exception.InnerException is SqlException { Number: 2601 or 2627 } sql
        && sql.Message.Contains("IX_BackofficeRoles_Name", StringComparison.Ordinal);
}
