using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Catalogs.Queries;

public sealed record VisitFormResult(int Version, DateTimeOffset UpdatedAt, int MaxVisitorsPerRequest,
    VisitFormSection[] Sections, VisitFormRejectionReason[] RejectionReasons)
{
    internal static VisitFormResult From(VisitFormConfiguration configuration, IEnumerable<RejectionReason> reasons) =>
        new(configuration.Version, configuration.UpdatedAt, configuration.MaxVisitorsPerRequest,
            configuration.Fields.Where(field => field.DeletedAt is null).GroupBy(field => field.Section)
                .OrderBy(section => section.Key, StringComparer.Ordinal)
                .Select(section => new VisitFormSection(section.Key, section.OrderByDescending(field => field.Predefined)
                    .ThenBy(field => field.Order)
                    .Select(field => new VisitFormFieldResult(field.Id, field.Key, field.Name, field.Predefined,
                        field.Locked, field.Enabled, field.Required, field.Type, field.Order)).ToArray())).ToArray(),
            reasons.OrderBy(reason => reason.Order)
                .Select(reason => new VisitFormRejectionReason(reason.Id, reason.Code, reason.Name, reason.Active)).ToArray());
}

public sealed record VisitFormRejectionReason(Guid Id, string Code, string Name, bool Active);
public sealed record VisitFormSection(string Section, VisitFormFieldResult[] Fields);
public sealed record VisitFormFieldResult(Guid Id, string? Key, string Name, bool Predefined, bool Locked,
    bool Enabled, bool Required, string? Type, int Order);

public sealed class GetVisitFormConfiguration(CatalogsDbContext db)
{
    public async Task<VisitFormResult> HandleAsync(CancellationToken cancellationToken)
    {
        var form = await db.VisitFormConfigurations.AsNoTracking().AsSingleQuery().Include(row => row.Fields)
            .Select(row => new { Configuration = row, Reasons = db.RejectionReasons.ToArray() })
            .SingleAsync(cancellationToken);
        return VisitFormResult.From(form.Configuration, form.Reasons);
    }
}
