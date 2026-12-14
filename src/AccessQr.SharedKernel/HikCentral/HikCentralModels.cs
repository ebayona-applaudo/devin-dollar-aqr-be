using System.Globalization;
using System.Text.Json.Serialization;

namespace AccessQr.SharedKernel.HikCentral;

public sealed record ReservationAddRequest(
    string AppointStartTime, string AppointEndTime, int VisitReasonType,
    IReadOnlyList<ReservationVisitorEntry> VisitorInfoList, ReservationAccessRequest AccessInfo,
    string? VisitReasonDetail = null);

public sealed record ReservationVisitorEntry([property: JsonPropertyName("VisitorInfo")] ReservationVisitor VisitorInfo);
public sealed record ReservationVisitor(string VisitorFamilyName, string VisitorGivenName, int Gender = 0,
    string? Remark = null, int? CertificateType = null, string? CertificateNo = null);
public sealed record ReservationAccessRequest(int QrCodeValidNum, IReadOnlyList<ReservationLevelRequest> AccessLevelList);
public sealed record ReservationLevelRequest(ReservationLevelId AccessLevel);
public sealed record ReservationLevelId(long Id);
public sealed record ReservationAdded(string AppointRecordId, string VisitorId, string AppointCode, string QrCodeImage);
public sealed record ReservationDeleteRequest(string AppointRecordId);
public sealed record ReservationListRequest(int PageNo, int PageSize, string AppointStartTime, string AppointEndTime,
    string? AppointCode = null, string? VisitorName = null, int AppointState = -1);
public sealed record Reservation([property: JsonPropertyName("appointID")] string AppointId,
    string AppointCode, int AppointStatus, string AppointStartTime, string AppointEndTime,
    ReservedVisitor VisitorInfo, ReservedAccess AccessInfo);
public sealed record ReservedVisitor(string VisitorId, string VisitorFamilyName, string VisitorGivenName, string? Remark,
    int? Gender, int? CertificateType, string? CertificateNo);
public sealed record ReservedAccess(int QrCodeValidNum, IReadOnlyList<ReservedLevelEntry> AccessLevelList);
public sealed record ReservedLevelEntry(ReservedLevel AccessLevel);
public sealed record ReservedLevel(long Id, ReservedLevelInfo? BaseInfo);
public sealed record ReservedLevelInfo(string Name);

public sealed record VisitorStatusRequest(string VisitorId, string VisitTimePoint);
public sealed record VisitorStatus([property: JsonPropertyName("visitorStatus")] string Status);

public sealed record VisitorQrRequest(string VisitorId);
public sealed record VisitorQr([property: JsonPropertyName("qRCodeInfo")] VisitorQrInfo QrCodeInfo);
public sealed record VisitorQrInfo(string QrCodeImage, int? ValidDuration);

public sealed record HikCentralPage<T>(int Total, int PageNo, int PageSize,
    [property: JsonRequired] IReadOnlyList<T> List);
public sealed record AccessLevelListRequest(int PageNo, int PageSize, int Type);
public sealed record AccessLevel(string PrivilegeGroupId, string PrivilegeGroupName, string Description, int? IsDefault,
    LevelSchedule? TimeSchedule, [property: JsonPropertyName("ElementList")] IReadOnlyList<LevelElement>? ElementList)
{
    public ReservationLevelId? ToReservationLevelId() =>
        long.TryParse(PrivilegeGroupId, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? new ReservationLevelId(id)
            : null;
}
public sealed record LevelSchedule(string IndexCode, string Name);
public sealed record LevelElement([property: JsonPropertyName("ID")] string Id,
    [property: JsonPropertyName("BaseInfo")] LevelElementInfo BaseInfo);
public sealed record LevelElementInfo([property: JsonPropertyName("ElementType")] int ElementType,
    [property: JsonPropertyName("Name")] string Name, [property: JsonPropertyName("AreaName")] string AreaName,
    [property: JsonPropertyName("AreaID")] int AreaId);

public sealed record HikCentralVersion(string ProduceName, string SoftVersion);
