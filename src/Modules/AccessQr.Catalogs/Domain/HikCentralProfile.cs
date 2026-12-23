using AccessQr.SharedKernel.Domain;

namespace AccessQr.Catalogs.Domain;

public enum HikCentralProfileSyncState
{
    Active,
    DeletedInHikCentral
}

public sealed class HikCentralProfile : Entity
{
    private string _schedulesText = "N/A";

    public required string HikCentralId { get; init; }
    public required string Name { get; set; }
    public string Description { get; set; } = string.Empty;
    public string SchedulesText
    {
        get => _schedulesText;
        set => _schedulesText = string.IsNullOrWhiteSpace(value) ? "N/A" : value;
    }
    public string MetadataJson { get; set; } = "{}";
    public int ElementCount { get; set; }
    public HikCentralProfileSyncState SyncState { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public bool CreatedBySync { get; init; }
    public DateTimeOffset? LastSyncedAt { get; set; }
    public DateTimeOffset? ApproversUpdatedAt { get; set; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; set; }
}

public sealed class HikCentralExemptProfileName : Entity
{
    public required string Name { get; set; }
}
