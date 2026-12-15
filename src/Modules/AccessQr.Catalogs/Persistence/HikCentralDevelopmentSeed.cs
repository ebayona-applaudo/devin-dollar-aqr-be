using System.Text.Json;
using AccessQr.Catalogs.Domain;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Catalogs.Persistence;

public static class HikCentralDevelopmentSeed
{
    public static async Task ApplyAsync(CatalogsDbContext db, IAuditWriter audit, IUtcClock clock,
        CancellationToken cancellationToken = default)
    {
        if (await db.HikCentralProfiles.AnyAsync(cancellationToken))
            return;

        const string allDay = "Todos los días: 00:00 - 23:59";
        const string weekdays = "Lunes a Viernes: 08:00 - 18:00";
        var now = clock.UtcNow;
        HikCentralProfile[] profiles = [
            Profile("1", "Pluma", allDay, "1", "Acceso vehicular general"),
            Profile("2", "Molinete", allDay, "1", "Acceso peatonal general"),
            Profile("3", "Visitantes_SalaReuniones", weekdays, "2"),
            Profile("4", "Visitantes_Showroom", weekdays, "2"),
            Profile("5", "Visitantes_SalaConferencias", "", "1")
        ];
        foreach (var profile in profiles)
        {
            db.HikCentralProfiles.Add(profile);
            audit.Append(db, new AuditChange(AuditChange.SystemActor, "seed", nameof(HikCentralProfile),
                profile.Id.ToString(), null, JsonSerializer.Serialize(new
                {
                    profile.HikCentralId, profile.Name, profile.Description, profile.SchedulesText, profile.ElementCount
                }, JsonSerializerOptions.Web), null, "hikcentral-development-seed"));
        }
        await db.SaveChangesAsync(cancellationToken);

        HikCentralProfile Profile(string id, string name, string schedule, string scheduleIndex,
            string description = "") => new()
        {
            HikCentralId = id,
            Name = name,
            Description = description,
            SchedulesText = schedule,
            MetadataJson = JsonSerializer.Serialize(new
            {
                isDefault = 0,
                timeSchedule = new { indexCode = scheduleIndex },
                elementList = new[] { new { ID = id, BaseInfo = new
                {
                    ElementType = 6, Name = $"Door {id}", AreaName = "Area 1", AreaID = 1
                } } }
            }),
            ElementCount = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
    }
}
