using AccessQr.SharedKernel.Persistence;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class ListQueryTests
{
    [Theory]
    [InlineData(10, true)]
    [InlineData(25, true)]
    [InlineData(50, true)]
    [InlineData(0, false)]
    [InlineData(5, false)]
    [InlineData(20, false)]
    [InlineData(100, false)]
    public void Validates_the_common_page_sizes(int size, bool valid)
    {
        var validation = new ListPageValidator(["name"]).Validate(new ListPage(PageSize: size));
        Assert.Equal(valid, validation.IsValid);
        if (!valid)
        {
            var error = Assert.Single(validation.Errors);
            Assert.Equal("pageSize", error.PropertyName);
            Assert.Equal("pageSize must be one of: 10, 25, 50.", error.ErrorMessage);
        }
    }

    [Theory]
    [InlineData("%", "%~%%")]
    [InlineData("_", "%~_%")]
    [InlineData("[Fake]", "%~[Fake~]%")]
    [InlineData("~", "%~~%")]
    public void Escapes_literals_in_the_like_pattern(string value, string pattern) =>
        Assert.Equal(pattern, ListQuery.LiteralContainsPattern(value));

    [Fact]
    public void Sorts_multi_value_columns_by_the_lowest_displayed_value()
    {
        var supervisorAndAuditor = new RoleNames(["Supervisor", "Auditor"]);
        var bodega = new RoleNames(["Bodega"]);
        var sort = ListQuery.LowestTextSort((RoleNames row) => row.Names);
        Assert.Equal([supervisorAndAuditor, bodega], sort(new[] { bodega, supervisorAndAuditor }.AsQueryable(), false));
    }

    [Fact]
    public void Reads_repeated_fixed_values_and_rejects_unlisted_values()
    {
        var parameters = new ListParameters(new Dictionary<string, string[]>
        {
            ["state"] = ["active", "INACTIVE", "active"],
            ["invalid"] = ["other"],
        });
        Assert.Equal(["ACTIVE", "INACTIVE"], parameters.FixedValues("STATE", "ACTIVE", "INACTIVE"));
        Assert.Equal("invalid", Assert.Single(Assert.Throws<ListValidationException>(() =>
            parameters.FixedValues("invalid", "ACTIVE", "INACTIVE")).Errors).PropertyName);
    }

    private sealed record RoleNames(string[] Names);
}
