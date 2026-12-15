using System.Text.Json;
using System.Text.Json.Serialization;
using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Catalogs.Commands;

public sealed record BuildingStatusResult(Guid Id, string Code, string Name, string Status, DateTimeOffset? ArchivedAt);

public sealed class ChangeBuildingStatus(CatalogsDbContext db, IUtcClock clock, IAuditWriter audit)
{
    public const string NotFoundCode = "BUILDING_NOT_FOUND";
    public const string Deactivated = "BUILDING_DEACTIVATED";
    public const string Activated = "BUILDING_ACTIVATED";
    public const string Unarchived = "BUILDING_UNARCHIVED";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper) }
    };

    public Task<BuildingStatusResult> ChangeStatusAsync(Guid id, BuildingStatus status, Guid actor,
        string? ipAddress, string correlationId, CancellationToken cancellationToken) =>
        ApplyAsync(id, status == BuildingStatus.Active ? Activated : Deactivated,
            (building, now) => building.ChangeStatus(status, now), actor, ipAddress, correlationId, cancellationToken);

    public Task<BuildingStatusResult> UnarchiveAsync(Guid id, Guid actor, string? ipAddress, string correlationId,
        CancellationToken cancellationToken) =>
        ApplyAsync(id, Unarchived, (building, now) => building.Unarchive(now), actor, ipAddress, correlationId,
            cancellationToken);

    private async Task<BuildingStatusResult> ApplyAsync(Guid id, string action,
        Action<Building, DateTimeOffset> transition, Guid actor, string? ipAddress, string correlationId,
        CancellationToken cancellationToken)
    {
        var building = await db.Buildings.SingleOrDefaultAsync(row => row.Id == id, cancellationToken)
            ?? throw new ResourceNotFoundException(NotFoundCode);
        var before = Snapshot(building);
        transition(building, clock.UtcNow);
        audit.Append(db, new AuditChange(actor.ToString(), action, nameof(Building), building.Id.ToString(),
            before, Snapshot(building), ipAddress, correlationId));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new InvalidTransitionException();
        }

        return new(building.Id, building.Code, building.Name, StatusCode(building.Status),
            building.ArchivedAt?.ToUniversalTime());
    }

    public static string StatusCode(BuildingStatus status) =>
        status == BuildingStatus.Active ? "ACTIVE" : "INACTIVE";

    private static string Snapshot(Building building) =>
        JsonSerializer.Serialize(new { building.Status, building.ArchivedAt }, Json);
}
