using System.Linq.Expressions;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Wolverine.Attributes;

namespace AccessQr.IdentityAccess.Queries;

public sealed record ListRoles(
    ListPage Page, string Tab, string? Name, int? MinActiveUserCount, int? MaxActiveUserCount,
    DateTimeOffset? CreatedFrom, DateTimeOffset? CreatedTo, DateTimeOffset? UpdatedFrom, DateTimeOffset? UpdatedTo);

public sealed record RoleListCounters(int Active, int Inactive, int Archived);

public sealed record RoleListItem
{
    public Guid Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public int ActiveUserCount { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public required string Status { get; init; }
    public DateTimeOffset? ArchivedAt { get; init; }
    public bool HierarchicalProtection { get; init; }
}

public sealed record RoleListResult(RoleListCounters Counters, Pagination Pagination, RoleListItem[] Items);

public static class ListRolesHandler
{
    private const string DefaultSort = "createdAt";
    private const bool DefaultDescending = true;
    private static readonly Expression<Func<RoleListItem, Guid>> Id = row => row.Id;
    private static readonly Dictionary<string, Func<IQueryable<RoleListItem>, bool, IOrderedQueryable<RoleListItem>>> Sorts =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["name"] = ListQuery.TextSort((RoleListItem row) => row.Name),
            ["activeUserCount"] = ListQuery.Sort((RoleListItem row) => row.ActiveUserCount),
            ["createdAt"] = ListQuery.Sort((RoleListItem row) => row.CreatedAt),
            ["updatedAt"] = ListQuery.Sort((RoleListItem row) => row.UpdatedAt)
        };

    public static IEnumerable<string> SortKeys => Sorts.Keys;

    [NonTransactional]
    public static async Task<RoleListResult> Handle(ListRoles request, IdentityAccessDbContext db,
        CancellationToken cancellationToken)
    {
        var roles = db.BackofficeRoles.AsNoTracking();
        var counters = await roles.GroupBy(_ => 1)
            .Select(group => new RoleListCounters(
                group.Count(role => role.ArchivedAt == null && role.Status == RoleStatus.Active),
                group.Count(role => role.ArchivedAt == null && role.Status == RoleStatus.Inactive),
                group.Count(role => role.ArchivedAt != null)))
            .SingleOrDefaultAsync(cancellationToken) ?? new RoleListCounters(0, 0, 0);
        var (pagination, items) = await ListQuery.ReadAsync(FilterRows(request, db), request.Page, Sorts,
            DefaultSort, DefaultDescending, Id, cancellationToken);

        return new RoleListResult(counters, pagination, items);
    }

    internal static IOrderedQueryable<RoleListItem> OrderedRows(ListRoles request, IdentityAccessDbContext db) =>
        ListQuery.Order(FilterRows(request, db), request.Page, Sorts, DefaultSort, DefaultDescending, Id);

    private static IQueryable<RoleListItem> FilterRows(ListRoles request, IdentityAccessDbContext db)
    {
        var roles = db.BackofficeRoles.AsNoTracking();
        roles = request.Tab switch
        {
            "ARCHIVED" => roles.Where(role => role.ArchivedAt != null),
            "INACTIVE" => roles.Where(role => role.ArchivedAt == null && role.Status == RoleStatus.Inactive),
            _ => roles.Where(role => role.ArchivedAt == null && role.Status == RoleStatus.Active)
        };

        var activeUsers = db.Users.Where(user => user.Status == UserStatus.Active);
        return roles.Select(role => new RoleListItem
            {
                Id = role.Id,
                Name = role.Name,
                Description = role.Description,
                ActiveUserCount = activeUsers.Count(user => user.Roles.Any(link => link.RoleId == role.Id)),
                CreatedAt = role.CreatedAt,
                UpdatedAt = role.UpdatedAt,
                Status = role.Status == RoleStatus.Active ? "ACTIVE" : "INACTIVE",
                ArchivedAt = role.ArchivedAt,
                HierarchicalProtection = role.IsProtected
            })
            .WhereTextContains(row => row.Name, request.Name)
            .WhereRange(row => row.ActiveUserCount, request.MinActiveUserCount, request.MaxActiveUserCount)
            .WhereRange(row => row.CreatedAt, request.CreatedFrom, request.CreatedTo)
            .WhereRange(row => row.UpdatedAt, request.UpdatedFrom, request.UpdatedTo);
    }
}
