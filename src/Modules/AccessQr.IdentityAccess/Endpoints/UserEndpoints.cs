using System.Globalization;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.IdentityAccess.Queries;
using AccessQr.SharedKernel.Csv;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Wolverine;

namespace AccessQr.IdentityAccess.Endpoints;

public static class UserEndpoints
{
    private const string Path = "/api/v1/users";
    private const string ReadPermission = "USERS_ADMINISTRATION:READ";
    private static readonly CsvColumn<ListUsersHandler.UserRow>[] ExportColumns =
    [
        new("ID", row => row.Code),
        new("Empleado", row => $"{row.FirstName} {row.LastName}".Trim()),
        new("Correo electrónico", row => row.Email),
        new("Área", row => row.Department),
        new("Rol", row => string.Join("; ", row.Roles.Select(role => role.Name))),
        new("Estado", row => row.ArchivedAt != null ? "Archivado" : row.Status == UserStatus.Active ? "Activo" : "Inactivo"),
        new("Fecha y hora de creación", row => row.CreatedAt),
        new("Fecha y hora de Modificación", row => row.UpdatedAt)
    ];

    public static IEndpointRouteBuilder MapUserEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Path, async (HttpRequest request, IMessageBus bus, UserTimeOffset offset,
                CancellationToken cancellationToken) =>
            {
                var parameters = ReadParameters(request);
                var query = ReadQuery(parameters, parameters.ReadPage(ListUsersHandler.SortKeys), offset);
                return TypedResults.Ok(await bus.InvokeAsync<UserListResult>(query, cancellationToken));
            })
            .RequireBackofficePermission(ReadPermission);
        endpoints.MapGet($"{Path}/export", (HttpContext context, IdentityAccessDbContext db, UserTimeOffset offset,
                CsvExporter exporter, CancellationToken cancellationToken) =>
            {
                var parameters = ReadParameters(context.Request);
                var query = ReadQuery(parameters, parameters.ReadSort(ListUsersHandler.SortKeys), offset);
                var tab = query.Tab switch
                {
                    "INACTIVE" => "Inactivos",
                    "ARCHIVED" => "Archivados",
                    _ => "Activos"
                };
                return exporter.ExportAsync(context, db, ListUsersHandler.ExportRows(query, db),
                    new CsvExport<ListUsersHandler.UserRow>("Usuarios", tab, ExportColumns), cancellationToken);
            })
            .RequireBackofficePermission(ReadPermission);
        return endpoints;
    }

    private static ListParameters ReadParameters(HttpRequest request) =>
        new(request.Query.Select(pair =>
            KeyValuePair.Create(pair.Key, pair.Value.Select(value => value ?? string.Empty).ToArray())));

    private static ListUsers ReadQuery(ListParameters parameters, ListPage page, UserTimeOffset offset)
    {
        var tab = parameters.FixedValue("tab", "ACTIVE", "INACTIVE", "ARCHIVED") ?? "ACTIVE";
        var code = parameters.Text("userCodeFilter");
        if (code?.Any(character => !char.IsAsciiDigit(character)) == true)
            throw ListParameters.Invalid("userCodeFilter", "userCodeFilter must contain digits only.");
        var created = ReadRange(parameters, offset, "createdFromFilter", "createdToFilter");
        var updated = ReadRange(parameters, offset, "updatedFromFilter", "updatedToFilter");
        return new ListUsers(page, tab, parameters.Text("searchFilter"), code,
            parameters.Text("nameFilter"), parameters.Text("emailFilter"), parameters.Text("departmentFilter"),
            parameters.Text("roleFilter"), created.From, created.To, updated.From, updated.To);
    }

    private static (DateTimeOffset? From, DateTimeOffset? To) ReadRange(ListParameters parameters,
        UserTimeOffset offset, string fromField, string toField)
    {
        var from = ReadBound(parameters, offset, fromField, false);
        var to = ReadBound(parameters, offset, toField, true);
        if (from > to)
            throw ListParameters.Invalid(fromField, $"{fromField} must be on or before {toField}.");
        return (from, to);
    }

    private static DateTimeOffset? ReadBound(ListParameters parameters, UserTimeOffset offset, string field, bool end)
    {
        if (parameters.Text(field) is not { } value)
            return null;
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            var range = ListQuery.ToUtcRange(offset, end ? (null, day) : (day, null), field, field);
            return end ? range.To : range.From;
        }

        if (!DateTime.TryParseExact(value, ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            throw ListParameters.Invalid(field, $"{field} must be a date or local ISO date and time.");
        try
        {
            return new DateTimeOffset(local, TimeSpan.FromHours(offset.Hours)).ToUniversalTime();
        }
        catch (ArgumentOutOfRangeException)
        {
            throw ListParameters.Invalid(field, $"{field} is outside the supported UTC date range.");
        }
    }
}
