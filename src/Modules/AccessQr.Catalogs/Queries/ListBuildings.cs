using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Wolverine.Attributes;

namespace AccessQr.Catalogs.Queries;

public sealed record ListBuildings(ListPage Page, string Tab, string? Code, string? Name, string? Address,
    BuildingStatus[] Statuses, string? Administrator);

public sealed record BuildingListCounters(int Active, int Inactive, int Archived);
public sealed record BuildingListItem(Guid Id, string Code, string Name, string Address, int ActiveTenantCount,
    string Status, DateTimeOffset? ArchivedAt, BuildingAdministratorItem[] Administrators)
{
    public static BuildingListItem From(Building row, IEnumerable<BuildingAdministratorItem> administrators) =>
        new(row.Id, row.Code, row.Name, row.Address, row.ActiveTenantCount,
            row.Status == BuildingStatus.Active ? "ACTIVE" : "INACTIVE", row.ArchivedAt?.ToUniversalTime(),
            administrators.OrderBy(admin => admin.Type != "PRINCIPAL")
                .ThenBy(admin => admin.FirstName, StringComparer.InvariantCultureIgnoreCase)
                .ThenBy(admin => admin.LastName, StringComparer.InvariantCultureIgnoreCase)
                .ThenBy(admin => admin.Email, StringComparer.OrdinalIgnoreCase).ToArray());
}

public sealed record BuildingAdministratorItem(Guid UserId, string FirstName, string LastName, string Email, string Type);
public sealed record BuildingListResult(BuildingListCounters Counters, Pagination Pagination, BuildingListItem[] Items);

public static class ListBuildingsHandler
{
    private sealed record AdministratorRow(Guid BuildingId, Guid UserId, string FirstName, string LastName, string Email,
        string Type);

    private static readonly Dictionary<string, Func<IQueryable<Building>, bool, IOrderedQueryable<Building>>> Sorts =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["code"] = ListQuery.Sort((Building row) => EF.Property<long>(row, "CodeNumber")),
            ["name"] = ListQuery.TextSort((Building row) => row.Name),
            ["address"] = ListQuery.TextSort((Building row) => row.Address),
            ["activeTenantCount"] = ListQuery.Sort((Building row) => row.ActiveTenantCount),
            ["status"] = ListQuery.Sort((Building row) => row.Status)
        };

    public static IEnumerable<string> SortKeys => Sorts.Keys.Append("administrator");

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
        var administrators = db.Database.SqlQueryRaw<AdministratorRow>(
            "SELECT BuildingId, UserId, FirstName, LastName, Email, Type FROM [people].[BuildingAdministratorDirectory]");
        if (request.Administrator is { Length: > 0 } match)
        {
            var matching = administrators.WhereTextContains(admin => admin.FirstName + " " + admin.LastName, match)
                .Union(administrators.WhereTextContains(admin => admin.Email, match));
            filtered = filtered.Where(building => matching.Any(admin => admin.BuildingId == building.Id));
        }
        var sorts = new Dictionary<string, Func<IQueryable<Building>, bool, IOrderedQueryable<Building>>>(Sorts)
        {
            ["administrator"] = ListQuery.LowestTextSort((Building row) =>
                administrators.Where(admin => admin.BuildingId == row.Id).Select(admin => admin.FirstName + " " + admin.LastName))
        };
        var (pagination, items) = await ListQuery.ReadAsync(filtered, request.Page, sorts, "name", false,
            row => row.Id, cancellationToken);
        if (items.Length == 0)
            return new BuildingListResult(counters, pagination, []);
        var ids = items.Select(item => item.Id).ToArray();
        var assigned = await administrators.Where(admin => ids.Contains(admin.BuildingId)).ToArrayAsync(cancellationToken);
        var byBuilding = assigned.ToLookup(admin => admin.BuildingId,
            admin => new BuildingAdministratorItem(admin.UserId, admin.FirstName, admin.LastName, admin.Email, admin.Type));
        return new BuildingListResult(counters, pagination,
            items.Select(row => BuildingListItem.From(row, byBuilding[row.Id])).ToArray());
    }
}
