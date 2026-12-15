namespace AccessQr.Catalogs.Domain;

public sealed class Area
{
    public const int MaxNameLength = 200;

    public required Guid Id { get; init; }
    public required string Name { get; set; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; set; }
}

public sealed class ProfileArea
{
    public required Guid ProfileId { get; init; }
    public required Guid AreaId { get; init; }
    public required DateTimeOffset AssignedAt { get; init; }
}
