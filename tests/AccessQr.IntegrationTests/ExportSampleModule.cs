using System.Data.Common;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.SharedKernel.Csv;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AccessQr.IntegrationTests;

public sealed class ExportSample
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string Name { get; set; } = "";
    public bool Active { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed record ExportSampleList(Pagination Pagination, ExportSample[] Items);

/// <summary>A test-only list that proves the shared export pattern end to end.</summary>
public static class ExportSampleEndpoints
{
    public const string Path = "/api/v1/test-exports";
    public const string Permission = "ROLES_ADMINISTRATION:READ";
    public const string SlowName = "slow";

    private static readonly IReadOnlyDictionary<string, Func<IQueryable<ExportSample>, bool, IOrderedQueryable<ExportSample>>> Sorts =
        new Dictionary<string, Func<IQueryable<ExportSample>, bool, IOrderedQueryable<ExportSample>>>(StringComparer.OrdinalIgnoreCase)
        {
            ["name"] = ListQuery.TextSort((ExportSample row) => row.Name),
            ["createdAt"] = ListQuery.Sort((ExportSample row) => row.CreatedAt)
        };

    private static readonly CsvColumn<ExportSample>[] Columns =
    [
        new("Nombre", row => row.Name),
        new("Estado", row => row.Active ? "Activo" : "Inactivo"),
        new("Fecha de creación", row => row.CreatedAt)
    ];

    public static IEndpointRouteBuilder MapExportSampleEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Path, async (HttpRequest request, SampleDbContext db, UserTimeOffset offset,
                CancellationToken cancellationToken) =>
            {
                var parameters = Read(request);
                var (rows, _) = Filter(db, parameters, offset);
                var (pagination, items) = await ListQuery.ReadAsync(rows, parameters.ReadPage(Sorts.Keys), Sorts,
                    "createdAt", true, row => row.Id, cancellationToken);
                return TypedResults.Ok(new ExportSampleList(pagination, items));
            })
            .RequireBackofficePermission(Permission);
        endpoints.MapGet($"{Path}/export", (HttpContext context, SampleDbContext db, UserTimeOffset offset,
                CsvExporter exporter, CancellationToken cancellationToken) =>
            {
                var parameters = Read(context.Request);
                var (rows, tab) = Filter(db, parameters, offset);
                var ordered = ListQuery.Order(rows, parameters.ReadSort(Sorts.Keys), Sorts, "createdAt", true,
                    row => row.Id);
                return exporter.ExportAsync(context, db, ordered,
                    new CsvExport<ExportSample>("Muestras", tab == "ACTIVE" ? "Activos" : "Inactivos", Columns),
                    cancellationToken);
            })
            .RequireBackofficePermission(Permission);
        return endpoints;
    }

    private static ListParameters Read(HttpRequest request) =>
        new(request.Query.Select(pair =>
            KeyValuePair.Create(pair.Key, pair.Value.Select(value => value ?? string.Empty).ToArray())));

    private static (IQueryable<ExportSample> Rows, string Tab) Filter(SampleDbContext db, ListParameters parameters,
        UserTimeOffset offset)
    {
        var tab = parameters.FixedValue("tab", "ACTIVE", "INACTIVE") ?? "ACTIVE";
        var name = parameters.Text("name");
        var created = ListQuery.ToUtcRange(offset, parameters.DateRange("createdFrom", "createdTo"),
            "createdFrom", "createdTo");
        var rows = db.ExportSamples.AsNoTracking()
            .Where(row => row.Active == (tab == "ACTIVE"))
            .WhereTextContains(row => row.Name, name)
            .WhereRange(row => row.CreatedAt, created.From, created.To);
        return (name == SlowName ? rows.TagWith(SlowQueryInterceptor.Tag) : rows, tab);
    }
}

/// <summary>Delays tagged queries so tests can exceed the export timeout without large data sets.</summary>
public sealed class SlowQueryInterceptor : DbCommandInterceptor
{
    public const string Tag = "slow-export";
    public static readonly SlowQueryInterceptor Instance = new();

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Delay(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Delay(command);
        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }

    private static void Delay(DbCommand command)
    {
        if (command.CommandText.Contains($"-- {Tag}", StringComparison.Ordinal))
            command.CommandText = $"WAITFOR DELAY '00:00:05';{Environment.NewLine}{command.CommandText}";
    }
}
