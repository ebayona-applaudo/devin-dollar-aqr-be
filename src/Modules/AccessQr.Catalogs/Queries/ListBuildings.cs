using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Wolverine.Attributes;

namespace AccessQr.Catalogs.Queries;

public sealed record ListBuildings(ListPage Page, string Tab, string? Code, string? Name, string? Address,
    BuildingStatus[] Statuses);

public sealed record BuildingListCounters(int Active, int Inactive, int Archived);
public sealed record BuildingListItem(Guid Id, string Code, string Name, string Address, int ActiveTenantCount,
    string Status, DateTimeOffset? ArchivedAt, string[] Administrators);
public sealed record BuildingListResult(BuildingListCounters Counters, Pagination Pagination, BuildingListItem[] Items);

public static class ListBuildingsHandler
{
    private static readonly Dictionary<string, Func<IQueryable<Building>, bool, IOrderedQueryable<Building>>> Sorts =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["code"] = ListQuery.Sort((Building row) => EF.Property<long>(row, "CodeNumber")),
            ["name"] = ListQuery.TextSort((Building row) => row.Name),
            ["address"] = ListQuery.TextSort((Building row) => row.Address),
            ["activeTenantCount"] = ListQuery.Sort((Building row) => row.ActiveTenantCount),
            ["status"] = ListQuery.Sort((Building row) => row.Status)
        };

    public static IEnumerable<string> SortKeys => Sorts.Keys;

    [NonTransactional]
    public static async Task<BuildingListResult> Handle(ListBuildings request, CatalogsDbContext db,
        CancellationToken cancellationToken)
    {
        var buildings = db.Buildings.AsNoTracking();
        var counters = await buildings.GroupBy(_ => 1)
            .Select(group => new BuildingListCounters(
                group.Count(row => row.ArchivedAt == null && row.Status == BuildingStatus.Active),
                group.Count(row => row.ArchivedAt == null && row.Status == BuildingStatus.Inactive),
                group.Count(row => row.ArchivedAt != null)))
            .SingleOrDefaultAsync(cancellationToken) ?? new BuildingListCounters(0, 0, 0);
        var tabRows = request.Tab switch
        {
            "ARCHIVED" => buildings.Where(row => row.ArchivedAt != null),
            "INACTIVE" => buildings.Where(row => row.ArchivedAt == null && row.Status == BuildingStatus.Inactive),
            _ => buildings.Where(row => row.ArchivedAt == null && row.Status == BuildingStatus.Active)
        };
        var filtered = tabRows.WhereTextContains(row => row.Code, request.Code)
            .WhereTextContains(row => row.Name, request.Name)
            .WhereTextContains(row => row.Address, request.Address)
            .WhereFixedValues(row => row.Status, request.Statuses);
        var (pagination, items) = await ListQuery.ReadAsync(filtered, request.Page, Sorts, "name", false,
            row => row.Id, cancellationToken);
        return new BuildingListResult(counters, pagination, items.Select(row => new BuildingListItem(
            row.Id, row.Code, row.Name, row.Address, row.ActiveTenantCount,
            row.Status == BuildingStatus.Active ? "ACTIVE" : "INACTIVE", row.ArchivedAt?.ToUniversalTime(), [])).ToArray());
    }
}
