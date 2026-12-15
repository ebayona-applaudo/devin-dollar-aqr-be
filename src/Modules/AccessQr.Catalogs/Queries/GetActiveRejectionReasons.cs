using AccessQr.Catalogs.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Catalogs.Queries;

public sealed record ActiveRejectionReason(Guid Id, string Code, string Name);

public sealed class GetActiveRejectionReasons(CatalogsDbContext db)
{
    public Task<ActiveRejectionReason[]> HandleAsync(CancellationToken cancellationToken) =>
        db.RejectionReasons.AsNoTracking().Where(reason => reason.Active).OrderBy(reason => reason.Order)
            .Select(reason => new ActiveRejectionReason(reason.Id, reason.Code, reason.Name))
            .ToArrayAsync(cancellationToken);
}
