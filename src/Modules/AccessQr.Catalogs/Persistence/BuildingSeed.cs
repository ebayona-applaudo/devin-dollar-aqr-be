using AccessQr.Catalogs.Domain;
using AccessQr.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Catalogs.Persistence;

public static class BuildingSeed
{
    public static async Task ApplyAsync(CatalogsDbContext db, IUtcClock clock, CancellationToken cancellationToken)
    {
        var existing = await db.Buildings.Where(row => row.Code == "ED-001" || row.Code == "ED-002")
            .Select(row => row.Code).ToListAsync(cancellationToken);
        if (!existing.Contains("ED-001"))
            db.Buildings.Add(new Building("ED-001", "Eleva 460", "Calle norte 789, Centro", clock.UtcNow));
        if (!existing.Contains("ED-002"))
            db.Buildings.Add(new Building("ED-002", "Torre Murano", "Boulevard Este 321, Este", clock.UtcNow));
        await db.SaveChangesAsync(cancellationToken);
    }
}
