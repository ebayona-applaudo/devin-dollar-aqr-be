using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Catalogs.Queries;

public sealed record HikCentralProfileApprover(Guid UserId, string Name, string Email);

public sealed record HikCentralProfileListItem(
    Guid Id, string HikCentralId, string Name, string Description, string SchedulesText,
    HikCentralProfileApprover? MainApprover, HikCentralProfileApprover? BackupApprover,
    string Classification, bool RequiresApprover);

public sealed record HikCentralSyncSummary(DateTimeOffset? LastSyncedAt);

public sealed record HikCentralProfileListResult(
    string Section, HikCentralSyncSummary Sync, Pagination Pagination, HikCentralProfileListItem[] Items);

public sealed class ListHikCentralProfiles(CatalogsDbContext db)
{
    public const string WithoutMain = "WITHOUT_MAIN";
    public const string WithMain = "WITH_MAIN";
    public const string NoApproverRequired = "NO_APPROVER_REQUIRED";

    private static readonly Dictionary<string, Func<IQueryable<HikCentralProfile>, bool,
        IOrderedQueryable<HikCentralProfile>>> Sorts = new(StringComparer.OrdinalIgnoreCase)
        {
            ["name"] = ListQuery.TextSort((HikCentralProfile row) => row.Name)
        };

    public static IEnumerable<string> SortKeys => Sorts.Keys;

    public async Task<HikCentralProfileListResult> HandleAsync(string section, ListPage page,
        CancellationToken cancellationToken)
    {
        var active = db.HikCentralProfiles.AsNoTracking()
            .Where(profile => profile.SyncState == HikCentralProfileSyncState.Active);
        var rows = section switch
        {
            WithoutMain => active.Where(profile => !db.HikCentralExemptProfileNames.Any(exempt =>
                EF.Functions.Collate(exempt.Name.Trim(), ListQuery.TextCollation) == profile.Name.Trim())),
            WithMain => active.Where(_ => false),
            NoApproverRequired => active.Where(profile => db.HikCentralExemptProfileNames.Any(exempt =>
                EF.Functions.Collate(exempt.Name.Trim(), ListQuery.TextCollation) == profile.Name.Trim())),
            _ => throw new ArgumentOutOfRangeException(nameof(section))
        };

        var (pagination, profiles) = await ListQuery.ReadAsync(rows, page, Sorts, "name", false,
            row => row.Id, cancellationToken);
        var exemptSection = section == NoApproverRequired;
        var classification = exemptSection ? NoApproverRequired : "WITHOUT_APPROVER";
        var items = profiles.Select(profile => new HikCentralProfileListItem(profile.Id, profile.HikCentralId,
            profile.Name, profile.Description, profile.SchedulesText, null, null, classification, !exemptSection))
            .ToArray();
        var lastSyncedAt = await db.HikCentralProfileSyncRuns
            .Where(run => run.Result == HikCentralSyncResult.Success)
            .MaxAsync(run => (DateTimeOffset?)run.EndedAt, cancellationToken);

        return new HikCentralProfileListResult(section,
            new HikCentralSyncSummary(lastSyncedAt?.ToUniversalTime()), pagination, items);
    }
}
