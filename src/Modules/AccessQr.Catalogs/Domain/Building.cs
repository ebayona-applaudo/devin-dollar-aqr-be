using AccessQr.SharedKernel.Domain;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;

namespace AccessQr.Catalogs.Domain;

public enum BuildingStatus { Active, Inactive }

public sealed class Building : Entity
{
    internal Building(string code, string name, string address, DateTimeOffset createdAt)
    {
        Code = code;
        Name = name;
        Address = address;
        CreatedAt = UpdatedAt = createdAt.ToUniversalTime();
    }

    public string Code { get; private set; }
    public string Name { get; private set; }
    public string Address { get; private set; }
    public BuildingStatus Status { get; private set; } = BuildingStatus.Active;
    public int ActiveTenantCount { get; private set; }
    public DateTimeOffset? ArchivedAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void ChangeStatus(BuildingStatus status, DateTimeOffset changedAt)
    {
        if (ArchivedAt is not null || Status == status)
            throw new InvalidTransitionException();
        Status = status;
        UpdatedAt = changedAt.ToUniversalTime();
    }

    public void Unarchive(DateTimeOffset changedAt)
    {
        if (ArchivedAt is null)
            throw new InvalidTransitionException();
        ArchivedAt = null;
        Status = BuildingStatus.Active;
        UpdatedAt = changedAt.ToUniversalTime();
    }

    public static async Task<Building> CreateAsync(string name, string address, IBusinessCodeGenerator codes,
        IUtcClock clock, CancellationToken cancellationToken = default)
        => await CreateAsync(name, address, BuildingStatus.Active, codes, clock, cancellationToken);

    public static async Task<Building> CreateAsync(string name, string address, BuildingStatus status,
        IBusinessCodeGenerator codes, IUtcClock clock, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(name.Length, 100, nameof(name));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(address.Length, 200, nameof(address));
        var code = await codes.NextAsync(BusinessCodeKind.Building, cancellationToken: cancellationToken);
        return new Building(code, name, address, clock.UtcNow) { Status = status };
    }
}
