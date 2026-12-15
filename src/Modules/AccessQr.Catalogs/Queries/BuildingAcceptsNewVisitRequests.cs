using AccessQr.Catalogs.Persistence;
using Microsoft.EntityFrameworkCore;
using Wolverine.Attributes;

namespace AccessQr.Catalogs.Queries;

public sealed record BuildingAcceptsNewVisitRequests(Guid BuildingId);

public static class BuildingAcceptsNewVisitRequestsHandler
{
    [NonTransactional]
    public static Task<bool> Handle(BuildingAcceptsNewVisitRequests request, CatalogsDbContext db,
        CancellationToken cancellationToken) =>
        db.Buildings.AsNoTracking().AnyAsync(row => row.Id == request.BuildingId
            && row.Status == Domain.BuildingStatus.Active && row.ArchivedAt == null, cancellationToken);
}
