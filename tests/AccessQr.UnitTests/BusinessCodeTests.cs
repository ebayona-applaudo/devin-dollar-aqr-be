using AccessQr.SharedKernel.Persistence;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class BusinessCodeTests
{
    [Theory]
    [InlineData(BusinessCodeKind.BackofficeUser, 1001, "1001")]
    [InlineData(BusinessCodeKind.DollarcityHost, 1, "DC-001")]
    [InlineData(BusinessCodeKind.ExternalHost, 1, "ANF-001")]
    [InlineData(BusinessCodeKind.Tenant, 1, "TNT-001")]
    [InlineData(BusinessCodeKind.Tenant, 1000, "TNT-1000")]
    [InlineData(BusinessCodeKind.BuildingAdministrator, 1, "ADM-001")]
    [InlineData(BusinessCodeKind.Building, 7, "ED-007")]
    public void Codes_use_the_exact_format_for_each_kind(BusinessCodeKind kind, long number, string expected) =>
        Assert.Equal(expected, BusinessCodeGenerator.Format(kind, number));

    [Fact]
    public void Request_code_uses_the_UTC_creation_year_and_grows_past_999()
    {
        var createdAt = new DateTimeOffset(2027, 1, 1, 0, 30, 0, TimeSpan.FromHours(1));

        Assert.Equal("SOL-2026-1000", BusinessCodeGenerator.Format(BusinessCodeKind.Request, 1000, createdAt));
    }
}
