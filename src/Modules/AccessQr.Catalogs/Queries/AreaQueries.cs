using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.SharedKernel.Options;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Catalogs.Queries;

public sealed record AreaItem(Guid Id, string Name);

public sealed class ListAreas(CatalogsDbContext db)
{
    public Task<AreaItem[]> HandleAsync(string? nameFilter, CancellationToken cancellationToken)
    {
        var areas = db.Areas.AsNoTracking();
        if (!string.IsNullOrEmpty(nameFilter))
        {
            var pattern = ListQuery.LiteralContainsPattern(nameFilter);
            areas = areas.Where(area => EF.Functions.Like(
                EF.Functions.Collate(area.Name, "Latin1_General_100_CI_AI"), pattern, "~"));
        }

        return areas.OrderBy(area => area.Name).Select(area => new AreaItem(area.Id, area.Name))
            .ToArrayAsync(cancellationToken);
    }
}

public sealed class GetProfileAreas(CatalogsDbContext db)
{
    public async Task<IReadOnlyList<AreaItem>> HandleAsync(Guid profileId, CancellationToken cancellationToken)
    {
        var areas = await HandleAsync([profileId], cancellationToken);
        return areas[profileId];
    }

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<AreaItem>>> HandleAsync(
        IEnumerable<Guid> profileIds, CancellationToken cancellationToken)
    {
        var ids = profileIds.Distinct().ToArray();
        if (ids.Length == 0)
            return new Dictionary<Guid, IReadOnlyList<AreaItem>>();

        var rows = await (from assignment in db.ProfileAreas.AsNoTracking()
                          join profile in db.HikCentralProfiles on assignment.ProfileId equals profile.Id
                          join area in db.Areas on assignment.AreaId equals area.Id
                          where ids.Contains(profile.Id) && profile.SyncState == HikCentralProfileSyncState.Active
                          orderby area.Name
                          select new { assignment.ProfileId, Item = new AreaItem(area.Id, area.Name) })
            .ToArrayAsync(cancellationToken);
        var grouped = rows.ToLookup(row => row.ProfileId, row => row.Item);
        return ids.ToDictionary(id => id, id => (IReadOnlyList<AreaItem>)grouped[id].ToArray());
    }
}

public sealed class AreaOptionListProvider(ListAreas query) : IOptionListProvider
{
    public string Key => "areas";

    public async Task<IReadOnlyList<OptionItem>> GetAsync(string language, CancellationToken cancellationToken) =>
        (await query.HandleAsync(null, cancellationToken))
        .Select(area => new OptionItem(area.Id.ToString(), area.Name)).ToArray();
}
