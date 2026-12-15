using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Catalogs.Queries;

public sealed record VisitFormResult(int Version, DateTimeOffset UpdatedAt, int MaxVisitorsPerRequest,
    VisitFormSection[] Sections)
{
    internal static VisitFormResult From(VisitFormConfiguration configuration) =>
        new(configuration.Version, configuration.UpdatedAt, configuration.MaxVisitorsPerRequest,
            configuration.Fields.Where(field => field.DeletedAt is null).GroupBy(field => field.Section)
                .OrderBy(section => section.Key, StringComparer.Ordinal)
                .Select(section => new VisitFormSection(section.Key, section.OrderByDescending(field => field.Predefined)
                    .ThenBy(field => field.Order)
                    .Select(field => new VisitFormFieldResult(field.Id, field.Key, field.Name, field.Predefined,
                        field.Locked, field.Enabled, field.Required, field.Type, field.Order)).ToArray())).ToArray());
}

public sealed record VisitFormSection(string Section, VisitFormFieldResult[] Fields);
public sealed record VisitFormFieldResult(Guid Id, string? Key, string Name, bool Predefined, bool Locked,
    bool Enabled, bool Required, string? Type, int Order);

public sealed class GetVisitFormConfiguration(CatalogsDbContext db)
{
    public async Task<VisitFormResult> HandleAsync(CancellationToken cancellationToken) =>
        VisitFormResult.From(await db.VisitFormConfigurations.AsNoTracking().Include(row => row.Fields)
            .SingleAsync(cancellationToken));
}
