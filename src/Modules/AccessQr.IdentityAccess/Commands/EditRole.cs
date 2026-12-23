using System.Text.Json;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.IdentityAccess.Queries;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.IdentityAccess.Commands;

public sealed record EditRoleRequest(string? Name, string? Description, Guid[]? PermissionIds, int Version);

public static class EditRole
{
    private const string VersionConflictCode = "ROLE_VERSION_CONFLICT";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<RoleDetails> ExecuteAsync(Guid id, EditRoleRequest request, Guid actor, string? ipAddress,
        string correlationId, IdentityAccessDbContext db, IAuditWriter audit, IUtcClock clock,
        PermissionCacheEviction eviction, CancellationToken cancellationToken)
    {
        var role = await db.BackofficeRoles.SingleOrDefaultAsync(row => row.Id == id, cancellationToken)
            ?? throw new ResourceNotFoundException(RoleDetails.NotFoundCode);
        if (role.ArchivedAt is not null)
            throw new StateConflictException("ROLE_ARCHIVED");
        if (role.Version != request.Version)
            throw new StateConflictException(VersionConflictCode);

        var (name, description, permissionIds) = RoleInput.Validate(request.Name, request.Description, request.PermissionIds);
        var permissionCodes = await RoleInput.ReadPermissionCodesAsync(permissionIds, db, cancellationToken);

        var before = new { role.Name, role.Description };
        var now = clock.UtcNow;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            role.Edit(name, description, now);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                throw new StateConflictException(VersionConflictCode);
            }
            catch (DbUpdateException exception) when (RoleInput.IsDuplicateName(exception))
            {
                throw ListParameters.Invalid("name", RoleInput.English
                    ? $"The role name '{name}' already exists on another role. Please enter a different name"
                    : $"El nombre de rol '{name}' ya existe en otro rol. Por favor ingresa otro nombre");
            }

            var grants = await db.RolePermissions.Where(grant => grant.RoleId == id)
                .Select(grant => new { Grant = grant, Code = grant.Permission.Module.Code + ":" + grant.Permission.Action })
                .ToArrayAsync(cancellationToken);
            var removed = grants.Where(row => !permissionCodes.ContainsKey(row.Grant.PermissionId)).ToArray();
            var added = permissionIds.Except(grants.Select(row => row.Grant.PermissionId)).ToArray();
            db.RolePermissions.RemoveRange(removed.Select(row => row.Grant));
            db.RolePermissions.AddRange(added.Select(permissionId => new RolePermission(id, permissionId)));

            audit.Append(db, new AuditChange(actor.ToString(), "ROLE_UPDATED", nameof(BackofficeRole), id.ToString(),
                JsonSerializer.Serialize(new
                {
                    before.Name,
                    before.Description,
                    PermissionCodesRemoved = removed.Select(row => row.Code).Order(StringComparer.Ordinal)
                }, Json),
                JsonSerializer.Serialize(new
                {
                    role.Name,
                    role.Description,
                    PermissionCodesAdded = added.Select(permissionId => permissionCodes[permissionId]).Order(StringComparer.Ordinal)
                }, Json),
                ipAddress, correlationId) { OccurredAtUtc = now });

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await eviction.EvictAsync(new PermissionChange.Role(id));
        return RoleDetails.From(role, permissionIds);
    }
}
