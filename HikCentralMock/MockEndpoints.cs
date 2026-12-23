using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace HikCentralMock;

internal static class MockEndpoints
{
    public static void Map(WebApplication app, MockStore store)
    {
        var artemis = app.MapGroup("/artemis/api");
        artemis.MapPost("/visitor/v2/appointment", (HttpRequest request) =>
            Read<AddRequest>(request, body => Add(body, store)));
        artemis.MapPost("/visitor/v1/appointment/single/delete", (HttpRequest request) =>
            Read<DeleteRequest>(request, body => store.Delete(Wire.RequiredText(body.AppointRecordId))
                ? Wire.Success("") : throw Wire.NotFound()));
        artemis.MapPost("/visitor/v1/appointment/appointmentlist", (HttpRequest request) =>
            Read<ReservationListRequest>(request, body => Reservations(body, store)));
        artemis.MapPost("/visitor/v1/appointment/getVisitorStatus", (HttpRequest request) =>
            Read<StatusRequest>(request, body => Status(body, store)));
        artemis.MapPost("/visitor/v1/visitor/qr/get", (HttpRequest request) =>
            Read<QrRequest>(request, body =>
            {
                var visitor = store.FindVisitor(Wire.RequiredText(body.VisitorId)) ?? throw Wire.NotFound();
                return Wire.Success(new { qRCodeInfo = new { qrCodeImage = visitor.Qr } });
            }));
        artemis.MapPost("/acs/v1/privilege/group", (HttpRequest request) =>
            Read<LevelListRequest>(request, body => Levels(body, store)));
        artemis.MapPost("/common/v1/version", () =>
            Wire.Success(new { produceName = "VMSPlatform", softVersion = "V3.0.1" }));

        app.MapGet("/health", () => Results.Ok());
        app.MapPost("/mock/reset", (HttpRequest request) =>
            Read<ResetRequest>(request, body =>
            {
                var seed = body.Seed ?? "default";
                if (seed is not ("default" or "empty" or "profile-sync-changes"
                    or "area-profile-renamed" or "area-profile-removed"))
                    throw Wire.NotFound();
                store.Reset(seed);
                return Wire.Success("");
            }, emptyBody: new ResetRequest(null)));
    }

    private static async Task<IResult> Read<T>(HttpRequest request, Func<T, IResult> operation, T? emptyBody = null)
        where T : class
    {
        try
        {
            if (request.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>() is { CanHaveBody: false })
                return operation(emptyBody ?? throw Wire.Required());
            var body = await JsonSerializer.DeserializeAsync<T>(request.Body, Wire.JsonOptions, request.HttpContext.RequestAborted);
            return operation(body ?? emptyBody ?? throw Wire.Required());
        }
        catch (JsonException)
        {
            var error = Wire.BadFormat();
            return Wire.Error(error.Code, error.Message);
        }
        catch (RequestError error)
        {
            return Wire.Error(error.Code, error.Message);
        }
    }

    private static IResult Add(AddRequest body, MockStore store)
    {
        var (start, end) = Window(body.AppointStartTime, body.AppointEndTime);
        var reason = Wire.InRange(body.VisitReasonType, 0, 4);
        var detail = reason == 4 ? Wire.RequiredText(body.VisitReasonDetail) : body.VisitReasonDetail;
        if (detail?.Length > 128)
            throw Wire.BadFormat();

        if (body.VisitorInfoList is not { Length: > 0 })
            throw Wire.Required();
        if (body.VisitorInfoList.Length > 1)
            throw Wire.OutOfRange();
        var visitor = body.VisitorInfoList[0]?.VisitorInfo ?? throw Wire.Required();
        var family = VisitorName(visitor.VisitorFamilyName);
        var given = VisitorName(visitor.VisitorGivenName);
        if (visitor.Gender is not null)
            Wire.InRange(visitor.Gender, 0, 2);
        if (visitor.Remark?.Length > 128 || visitor.CertificateNo?.Length > 20
            || (!string.IsNullOrEmpty(visitor.CertificateNo) && visitor.CertificateType is null)
            || visitor.CertificateType is not (null or 111 or 414 or 335))
            throw Wire.BadFormat();

        var access = body.AccessInfo ?? throw Wire.Required();
        var uses = Wire.InRange(access.QrCodeValidNum ?? 0, 0, 100);
        var levelIds = (access.AccessLevelList ?? []).Select(level => level?.AccessLevel?.Id ?? throw Wire.Required()).ToArray();

        var recordId = Guid.NewGuid().ToString("N");
        var visitorId = Guid.NewGuid().ToString("N");
        var appointCode = (Convert.ToUInt16(recordId[..4], 16) % 10_000).ToString("D4", CultureInfo.InvariantCulture);
        var qr = QrImage.Create(visitorId);
        store.Add(new Reservation(recordId, appointCode, 0, start.ToString(Wire.DateFormat, CultureInfo.InvariantCulture),
            end.ToString(Wire.DateFormat, CultureInfo.InvariantCulture),
            new Visitor(visitorId, family, given, visitor.Remark ?? "", visitor.Gender, visitor.CertificateType, visitor.CertificateNo),
            new Access(uses, [])), levelIds, qr);
        return Wire.Success(new { appointRecordId = recordId, visitorId, appointCode, qrCodeImage = qr });
    }

    private static IResult Reservations(ReservationListRequest body, MockStore store)
    {
        var pageNo = Wire.InRange(body.PageNo, 1, int.MaxValue);
        var pageSize = Wire.InRange(body.PageSize, 1, 500);
        var (start, end) = Window(body.AppointStartTime, body.AppointEndTime);
        var state = Wire.InRange(body.AppointState ?? -1, -1, 2);
        var items = store.Reservations().Where(item =>
            Wire.Time(item.AppointEndTime) >= start && Wire.Time(item.AppointStartTime) <= end
            && (state == -1 || item.AppointStatus == state)
            && (string.IsNullOrEmpty(body.AppointCode) || item.AppointCode == body.AppointCode)
            && (string.IsNullOrEmpty(body.VisitorName)
                || $"{item.VisitorInfo.VisitorFamilyName} {item.VisitorInfo.VisitorGivenName}".Contains(body.VisitorName, StringComparison.OrdinalIgnoreCase)
                || $"{item.VisitorInfo.VisitorGivenName} {item.VisitorInfo.VisitorFamilyName}".Contains(body.VisitorName, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        return Wire.Page(items, pageNo, pageSize);
    }

    private static IResult Status(StatusRequest body, MockStore store)
    {
        var id = Wire.RequiredText(body.VisitorId);
        Wire.Time(Wire.RequiredText(body.VisitTimePoint));
        var visitor = store.FindVisitor(id) ?? throw Wire.NotFound();
        var status = visitor.Reservation.AppointStatus switch { 0 => "0", 2 => "2", _ => "-1" };
        return Wire.Success(new { visitorStatus = status });
    }

    private static IResult Levels(LevelListRequest body, MockStore store)
    {
        var pageNo = Wire.InRange(body.PageNo, 1, int.MaxValue);
        var pageSize = Wire.InRange(body.PageSize, 1, 500);
        var type = Wire.InRange(body.Type, 1, 2);
        var levels = store.AccessLevels(type).Select(level => new LevelResponse(
            level.Id.ToString(CultureInfo.InvariantCulture), level.Name, level.Description,
            type == 2 ? level.IsDefault : null, level.TimeSchedule, level.ElementList)).ToArray();
        return Wire.Page(levels, pageNo, pageSize);
    }

    private static (DateTimeOffset Start, DateTimeOffset End) Window(string? startText, string? endText)
    {
        var start = Wire.Time(Wire.RequiredText(startText));
        var end = Wire.Time(Wire.RequiredText(endText));
        return end > start ? (start, end) : throw Wire.OutOfRange();
    }

    private static string VisitorName(string? value)
    {
        var name = Wire.RequiredText(value);
        return name.Length <= 256 && name.AsSpan().IndexOfAny("'/\\:*?\"|<>") < 0 ? name : throw Wire.BadFormat();
    }
}
