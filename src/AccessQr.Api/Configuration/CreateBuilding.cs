using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.Catalogs.Queries;
using AccessQr.CorporateDirectory;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.Notifications;
using AccessQr.People;
using AccessQr.People.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Wolverine;
using Wolverine.Attributes;

namespace AccessQr.Api.Configuration;

public sealed record CreateBuilding(string Name, string Address, BuildingStatus Status,
    BuildingEmployee[] Employees, bool SendInvitation, string Actor, string? Ip, string CorrelationId, int OffsetHours);

public sealed record BuildingEmployee(string Email, DirectoryUser DirectoryUser);

public static class CreateBuildingHandler
{
    [Transactional]
    public static async Task<BuildingListItem> Handle(CreateBuilding request, CatalogsDbContext catalogs,
        IBusinessCodeGenerator codes, IUtcClock clock, IAuditWriter audit, InvitationNotifications invitations,
        IConfiguration configuration, IMessageContext messages, CancellationToken cancellationToken)
    {
        var transaction = catalogs.Database.CurrentTransaction!.GetDbTransaction();
        await using var identity = new IdentityAccessDbContext(new DbContextOptionsBuilder<IdentityAccessDbContext>()
            .UseSqlServer(transaction.Connection!).Options);
        await using var people = new PeopleDbContext(new DbContextOptionsBuilder<PeopleDbContext>()
            .UseSqlServer(transaction.Connection!).Options);
        await identity.Database.UseTransactionAsync(transaction, cancellationToken);
        await people.Database.UseTransactionAsync(transaction, cancellationToken);

        var normalizedEmails = request.Employees.Select(employee => employee.Email.ToUpperInvariant()).ToArray();
        foreach (var email in normalizedEmails.Order(StringComparer.Ordinal))
        {
            var resource = "building-administrator:" + email;
            await catalogs.Database.ExecuteSqlInterpolatedAsync($"""
                DECLARE @result int;
                EXEC @result = sys.sp_getapplock @Resource={resource}, @LockMode='Exclusive', @LockOwner='Transaction';
                IF @result < 0 THROW 50000, 'Could not lock the building administrator.', 1;
                """, cancellationToken);
        }
        var accounts = (await identity.Users.Where(user => normalizedEmails.Contains(user.Email.ToUpper()))
            .ToListAsync(cancellationToken)).ToDictionary(user => user.Email, StringComparer.OrdinalIgnoreCase);
        foreach (var employee in request.Employees)
        {
            if (accounts.ContainsKey(employee.Email))
                continue;
            var data = employee.DirectoryUser;
            var user = new User(employee.Email, data.GivenName ?? data.DisplayName, data.Surname ?? "", data.Department,
                UserOrigin.Dollarcity, UserStatus.Active, createdAt: clock.UtcNow);
            identity.Users.Add(user);
            accounts.Add(employee.Email, user);
            Append(identity, "provision", nameof(User), user.Id, new { user.Email, user.Origin, user.Status });
        }
        await identity.SaveChangesAsync(cancellationToken);

        var building = await Building.CreateAsync(request.Name, request.Address, request.Status, codes, clock, cancellationToken);
        catalogs.Buildings.Add(building);
        await catalogs.SaveChangesAsync(cancellationToken);

        var userIds = accounts.Values.Select(user => user.Id).ToArray();
        var assignments = (await people.BuildingAdministrators.Where(row => userIds.Contains(row.UserId))
            .ToListAsync(cancellationToken)).ToLookup(row => row.UserId);
        var administrators = new List<BuildingAdministratorItem>();
        for (var index = 0; index < request.Employees.Length; index++)
        {
            var user = accounts[request.Employees[index].Email];
            var previous = assignments[user.Id];
            var type = index == 0 ? BuildingAdministratorType.PRINCIPAL : BuildingAdministratorType.SECONDARY;
            var assignment = previous.SingleOrDefault(row => row.BuildingId == null);
            if (assignment is null)
            {
                var code = await codes.NextAsync(BusinessCodeKind.BuildingAdministrator, cancellationToken: cancellationToken);
                assignment = new BuildingAdministrator(code, user.Id, previous.FirstOrDefault());
                people.BuildingAdministrators.Add(assignment);
            }
            var invite = request.SendInvitation && previous.All(row => row.BuildingId == null) &&
                assignment.InvitationStatus != BuildingInvitationStatus.CONFIRMED;
            assignment.Assign(building.Id, type);
            administrators.Add(new BuildingAdministratorItem(user.Id, user.GivenName, user.Surname, user.Email, type.ToString()));
            Append(people, "Asignar administrador de edificio", nameof(BuildingAdministrator), assignment.Id,
                new { buildingCode = building.Code, user.Email, Type = type.ToString() });
            if (!invite)
                continue;

            var baseUrl = configuration["WebApp:BaseUrl"];
            if (string.IsNullOrWhiteSpace(baseUrl))
                baseUrl = configuration["Email:WebAppBaseUrl"];
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var webApp) || webApp.Scheme is not ("https" or "http"))
                throw new InvalidOperationException("WebApp:BaseUrl or Email:WebAppBaseUrl must be configured to send invitations.");
            var value = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var link = $"{webApp.AbsoluteUri.TrimEnd('/')}/invitacion/{value}";
            var now = clock.UtcNow;
            var expiry = now.AddDays(configuration.GetValue("BuildingAdmins:InvitationLinkValidityDays", 7));
            assignment.RecordInvitation(now, expiry, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))));
            await invitations.QueueBuildingAdministratorAsync(catalogs, messages, user.Id, user.Email, user.GivenName,
                user.Surname, link, expiry, request.OffsetHours,
                new NotificationTrigger(request.Actor, building.Code, request.CorrelationId, request.Ip),
                [new InvitationBuilding(building.Code, building.Name,
                    type == BuildingAdministratorType.PRINCIPAL ? "Principal" : "Secundario")], cancellationToken);
        }
        await people.SaveChangesAsync(cancellationToken);

        var result = BuildingListItem.From(building, administrators);
        Append(catalogs, "Crear edificio", nameof(Building), building.Id, result);
        return result;

        void Append(ModuleDbContext context, string action, string entityType, Guid id, object after) =>
            audit.Append(context, new AuditChange(request.Actor, action, entityType, id.ToString(), null,
                JsonSerializer.Serialize(after, JsonSerializerOptions.Web), request.Ip, request.CorrelationId));
    }
}
