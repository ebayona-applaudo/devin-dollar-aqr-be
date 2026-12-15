using AccessQr.SharedKernel.Domain;

namespace AccessQr.Catalogs.Domain;

public enum HikCentralSyncOrigin
{
    Manual,
    Scheduled
}

public enum HikCentralSyncResult
{
    Success,
    Error
}

public sealed class HikCentralProfileSyncRun : Entity
{
    public required DateTimeOffset StartedAt { get; init; }
    public required DateTimeOffset EndedAt { get; init; }
    public required HikCentralSyncOrigin Origin { get; init; }
    public DateTimeOffset? ScheduledFor { get; init; }
    public Guid? ActorUserId { get; init; }
    public required string ActorEmail { get; init; }
    public string? OriginIp { get; init; }
    public int OffsetHours { get; init; }
    public required HikCentralSyncResult Result { get; init; }
    public int NewCount { get; init; }
    public int UpdatedCount { get; init; }
    public int UnchangedCount { get; init; }
    public int DeletedCount { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}
