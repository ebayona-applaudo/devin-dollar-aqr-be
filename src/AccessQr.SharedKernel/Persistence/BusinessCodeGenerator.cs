using System.Globalization;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.SharedKernel.Persistence;

public enum BusinessCodeKind
{
    BackofficeUser,
    DollarcityHost,
    ExternalHost,
    Tenant,
    Request,
    BuildingAdministrator,
    Building
}

public interface IBusinessCodeGenerator
{
    Task<string> NextAsync(BusinessCodeKind kind, DateTimeOffset? createdAt = null,
        CancellationToken cancellationToken = default);
}

public sealed class BusinessCodeGenerator(IDbContextFactory<BusinessCodeDbContext> contexts) : IBusinessCodeGenerator
{
    public async Task<string> NextAsync(BusinessCodeKind kind, DateTimeOffset? createdAt = null,
        CancellationToken cancellationToken = default)
    {
        var prefix = GetPrefix(kind, createdAt);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var sql = $"SELECT NEXT VALUE FOR [{BusinessCodeDbContext.Schema}].[{kind}]";
        var numbers = await db.Database.SqlQueryRaw<long>(sql).ToListAsync(cancellationToken);
        return FormatNumber(prefix, numbers.Single());
    }

    public static string Format(BusinessCodeKind kind, long number, DateTimeOffset? createdAt = null) =>
        FormatNumber(GetPrefix(kind, createdAt), number);

    private static string GetPrefix(BusinessCodeKind kind, DateTimeOffset? createdAt) => kind switch
    {
        BusinessCodeKind.BackofficeUser => "",
        BusinessCodeKind.DollarcityHost => "DC-",
        BusinessCodeKind.ExternalHost => "ANF-",
        BusinessCodeKind.Tenant => "TNT-",
        BusinessCodeKind.Request => "SOL-" + (createdAt ?? throw new ArgumentNullException(nameof(createdAt)))
            .UtcDateTime.ToString("yyyy", CultureInfo.InvariantCulture) + "-",
        BusinessCodeKind.BuildingAdministrator => "ADM-",
        BusinessCodeKind.Building => "ED-",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string FormatNumber(string prefix, long number) =>
        prefix + number.ToString(prefix.Length == 0 ? "D" : "D3", CultureInfo.InvariantCulture);
}
