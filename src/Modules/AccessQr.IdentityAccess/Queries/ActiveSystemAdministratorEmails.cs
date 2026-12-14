using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AccessQr.IdentityAccess.Queries;

public sealed class ActiveSystemAdministratorEmails
{
    private const string RoleName = "Administrador del Sistema";

    public async Task<string[]> ResolveAsync(ModuleDbContext producer, CancellationToken cancellationToken)
    {
        if (producer is IdentityAccessDbContext identity)
            return await QueryAsync(identity, cancellationToken);

        var options = new DbContextOptionsBuilder<IdentityAccessDbContext>()
            .UseSqlServer(producer.Database.GetDbConnection()).Options;
        await using var db = new IdentityAccessDbContext(options);
        await db.Database.UseTransactionAsync(producer.Database.CurrentTransaction!.GetDbTransaction(), cancellationToken);
        return await QueryAsync(db, cancellationToken);
    }

    private static Task<string[]> QueryAsync(IdentityAccessDbContext db, CancellationToken cancellationToken) =>
        db.Users.Where(user => user.Status == UserStatus.Active
            && user.Roles.Any(link => db.BackofficeRoles.Any(role => role.Id == link.RoleId
                && role.Status == RoleStatus.Active && role.Name == RoleName)))
            .Select(user => user.Email)
            .ToArrayAsync(cancellationToken);
}
