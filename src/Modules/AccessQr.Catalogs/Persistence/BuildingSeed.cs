using System.Text.Json;
using System.Text.Json.Serialization;
using AccessQr.Catalogs.Domain;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Catalogs.Persistence;

public static class BuildingSeed
{
    private const string AuditCorrelationId = "building-seed";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task ApplyAsync(CatalogsDbContext db, IAuditWriter audit, IUtcClock clock,
        CancellationToken cancellationToken)
    {
        var existing = await db.Buildings.Where(row => row.Code == "ED-001" || row.Code == "ED-002")
            .Select(row => row.Code).ToListAsync(cancellationToken);
        if (!existing.Contains("ED-001"))
            Add("ED-001", "Eleva 460", "Calle norte 789, Centro");
        if (!existing.Contains("ED-002"))
            Add("ED-002", "Torre Murano", "Boulevard Este 321, Este");
        await db.SaveChangesAsync(cancellationToken);

        void Add(string code, string name, string address)
        {
            var building = new Building(code, name, address, clock.UtcNow);
            db.Buildings.Add(building);
            var after = JsonSerializer.Serialize(new { building.Code, building.Name, building.Address, building.Status }, Json);
            audit.Append(db, new AuditChange(AuditChange.SystemActor, "seed", nameof(Building),
                building.Id.ToString(), null, after, null, AuditCorrelationId));
        }
    }
}
