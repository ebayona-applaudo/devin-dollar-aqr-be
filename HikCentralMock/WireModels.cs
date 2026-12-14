using System.Text.Json.Serialization;

namespace HikCentralMock;

internal record AddRequest(string? AppointStartTime, string? AppointEndTime, int? VisitReasonType, string? VisitReasonDetail,
    VisitorEntry?[]? VisitorInfoList, AccessRequest? AccessInfo);
internal record VisitorEntry([property: JsonPropertyName("VisitorInfo")] VisitorRequest? VisitorInfo);
internal record VisitorRequest(string? VisitorFamilyName, string? VisitorGivenName, int? Gender, string? Remark,
    int? CertificateType, string? CertificateNo);
internal record AccessRequest(int? QrCodeValidNum, LevelEntry?[]? AccessLevelList);
internal record LevelEntry(LevelId? AccessLevel);
internal record LevelId(long? Id);
internal record DeleteRequest(string? AppointRecordId);
internal record QrRequest(string? VisitorId);
internal record StatusRequest(string? VisitorId, string? VisitTimePoint);
internal record ReservationListRequest(int? PageNo, int? PageSize, string? AppointStartTime, string? AppointEndTime,
    string? AppointCode, string? VisitorName, int? AppointState);
internal record LevelListRequest(int? PageNo, int? PageSize, int? Type);
internal record ResetRequest(string? Seed);

internal record Reservation(
    [property: JsonPropertyName("appointID")] string AppointId,
    string AppointCode, int AppointStatus, string AppointStartTime, string AppointEndTime,
    Visitor VisitorInfo, Access AccessInfo);
internal record Visitor(string VisitorId, string VisitorFamilyName, string VisitorGivenName, string Remark,
    int? Gender, int? CertificateType, string? CertificateNo);
internal record Access(int QrCodeValidNum, AccessEntry[] AccessLevelList);
internal record AccessEntry(AccessLevelRef AccessLevel);
internal record AccessLevelRef(long Id, LevelBaseInfo BaseInfo);
internal record LevelBaseInfo(string Name);

internal record SeedLevel(long Id, int Type, string Name, string Description, int IsDefault, Schedule TimeSchedule,
    Element[] ElementList);
internal record Schedule(string IndexCode, string Name);
internal record LevelResponse(string PrivilegeGroupId, string PrivilegeGroupName, string Description,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? IsDefault, Schedule TimeSchedule,
    [property: JsonPropertyName("ElementList")] Element[] Elements);
internal record Element([property: JsonPropertyName("ID")] string Id, [property: JsonPropertyName("BaseInfo")] ElementInfo BaseInfo);
internal record ElementInfo(
    [property: JsonPropertyName("ElementType")] int ElementType,
    [property: JsonPropertyName("Name")] string Name,
    [property: JsonPropertyName("AreaName")] string AreaName,
    [property: JsonPropertyName("AreaID")] int AreaId);
