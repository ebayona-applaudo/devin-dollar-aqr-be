using AccessQr.Catalogs.Domain;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class BuildingTransitionTests
{
    private static readonly DateTimeOffset Created = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Changed = new(2026, 1, 2, 8, 0, 0, TimeSpan.FromHours(-6));

    [Fact]
    public async Task Deactivates_and_reactivates_with_a_UTC_modification_time()
    {
        var building = await NewAsync();

        building.ChangeStatus(BuildingStatus.Inactive, Changed);
        Assert.Equal(BuildingStatus.Inactive, building.Status);
        Assert.Equal(Changed, building.UpdatedAt);
        Assert.Equal(TimeSpan.Zero, building.UpdatedAt.Offset);

        building.ChangeStatus(BuildingStatus.Active, Changed.AddHours(1));
        Assert.Equal(BuildingStatus.Active, building.Status);
        Assert.Equal(Changed.AddHours(1), building.UpdatedAt);
    }

    [Theory]
    [InlineData(BuildingStatus.Active)]
    [InlineData(BuildingStatus.Inactive)]
    public async Task Rejects_repeating_the_current_status(BuildingStatus status)
    {
        var building = await NewAsync();
        if (status == BuildingStatus.Inactive)
            building.ChangeStatus(BuildingStatus.Inactive, Changed);

        Assert.Throws<InvalidTransitionException>(() => building.ChangeStatus(status, Changed.AddHours(1)));
        Assert.Equal(status, building.Status);
    }

    [Fact]
    public async Task Rejects_unarchiving_a_building_that_is_not_archived()
    {
        var building = await NewAsync();

        Assert.Throws<InvalidTransitionException>(() => building.Unarchive(Changed));
        Assert.Equal(Created, building.UpdatedAt);
    }

    private static Task<Building> NewAsync() =>
        Building.CreateAsync("Torre Norte", "Centro", new FixedCode(), new FixedClock());

    private sealed class FixedClock : IUtcClock
    {
        public DateTimeOffset UtcNow => Created;
    }

    private sealed class FixedCode : IBusinessCodeGenerator
    {
        public Task<string> NextAsync(BusinessCodeKind kind, DateTimeOffset? createdAt = null,
            CancellationToken cancellationToken = default) => Task.FromResult("ED-001");
    }
}
