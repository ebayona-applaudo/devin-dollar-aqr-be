using System.Text.Json;
using AccessQr.Catalogs.Persistence;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.People;
using AccessQr.People.Persistence;
using AccessQr.SharedKernel.Audit;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Api.Configuration;

internal static class BuildingAdministratorSeed
{
    public static async Task ApplyAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var people = services.GetRequiredService<PeopleDbContext>();
        var identity = services.GetRequiredService<IdentityAccessDbContext>();
        var catalogs = services.GetRequiredService<CatalogsDbContext>();
        var audit = services.GetRequiredService<IAuditWriter>();
        var fixtures = new[]
        {
            ("ADM-001", "ED-001", "building.admin@dollarcity.com", BuildingAdministratorType.PRINCIPAL, true),
            ("ADM-002", "ED-001", "ad.disabled@dollarcity.com", BuildingAdministratorType.SECONDARY, false),
            ("ADM-003", "ED-002", "dual.role@dollarcity.com", BuildingAdministratorType.PRINCIPAL, true)
        };
        foreach (var (code, buildingCode, email, type, confirmed) in fixtures)
        {
            if (await people.BuildingAdministrators.AnyAsync(row => row.Code == code, cancellationToken))
                continue;
            var userId = await identity.Users.Where(user => user.Email == email).Select(user => user.Id)
                .SingleOrDefaultAsync(cancellationToken);
            if (userId == Guid.Empty)
                continue;
            var buildingId = await catalogs.Buildings.Where(building => building.Code == buildingCode)
                .Select(building => building.Id).SingleAsync(cancellationToken);
            var assignment = new BuildingAdministrator(code, userId);
            assignment.Assign(buildingId, type);
            if (confirmed)
                assignment.ConfirmInvitation();
            people.BuildingAdministrators.Add(assignment);
            audit.Append(people, new AuditChange(AuditChange.SystemActor, "seed", nameof(BuildingAdministrator),
                assignment.Id.ToString(), null, JsonSerializer.Serialize(new { code, buildingCode, email, type = type.ToString() },
                    JsonSerializerOptions.Web), null, "building-administrator-seed"));
        }
        await people.SaveChangesAsync(cancellationToken);
    }
}
