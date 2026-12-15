using AccessQr.Catalogs.Domain;
using AccessQr.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Catalogs.Persistence;

public static class VisitFormSeed
{
    public static async Task ApplyAsync(CatalogsDbContext db, IUtcClock clock, CancellationToken cancellationToken)
    {
        if (await db.VisitFormConfigurations.AnyAsync(cancellationToken))
            return;

        var configuration = new VisitFormConfiguration(clock.UtcNow);
        Add("BASIC",
            ("firstName", "Nombres", true),
            ("lastName", "Apellidos", true),
            ("documentType", "Tipo de documento", false),
            ("documentNumber", "Número de documento", false),
            ("mobilePhone", "Celular", false),
            ("email", "Correo electrónico", false),
            ("company", "Empresa / Entidad", false),
            ("comment", "Comentario / Nota", false));
        Add("VISIT_DETAILS",
            ("host", "Anfitrión", true),
            ("visitReason", "Motivo de visita", true),
            ("validity", "Vigencia", true),
            ("usageCount", "Cantidad de usos", false),
            ("parkingRequired", "Parqueo requerido", false),
            ("specialAccessRequired", "Acceso especial requerido", false),
            ("attachments", "Archivos adjuntos", false));
        db.VisitFormConfigurations.Add(configuration);
        await db.SaveChangesAsync(cancellationToken);

        void Add(string section, params (string Key, string Name, bool Locked)[] fields) =>
            configuration.Fields.AddRange(fields.Select((field, index) =>
                new VisitFormField(configuration.Id, section, field.Key, field.Name, field.Locked, index + 1)));
    }
}
