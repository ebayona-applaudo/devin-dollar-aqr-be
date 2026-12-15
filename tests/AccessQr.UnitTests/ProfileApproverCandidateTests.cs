using AccessQr.Api.Configuration;
using AccessQr.CorporateDirectory;
using AccessQr.CorporateDirectory.Fake;
using AccessQr.SharedKernel.Errors;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class ProfileApproverCandidateTests
{
    [Fact]
    public async Task Returns_bounded_ordered_candidates_including_disabled_and_exact_upn()
    {
        DirectoryUser[] users = Enumerable.Range(1, 25).Reverse().Select(index =>
            new DirectoryUser($"user-{index}", $"Approver {index:00}", null, null, $"mail{index}@dollarcity.com",
                $"upn{index}@dollarcity.com", null, index != 1)).ToArray();
        var service = new ProfileApproverAssignments(null!, new FakeCorporateDirectory(users), null!, null!, null!, null!);
        var results = await service.SearchAsync("  approver  ", default);
        Assert.Equal(20, results.Total);
        Assert.Equal(Enumerable.Range(1, 20).Select(index => $"Approver {index:00}"), results.Results.Select(user => user.Name));
        Assert.False(results.Results[0].Enabled);
        var upn = await service.SearchAsync("UPN1@DOLLARCITY.COM", default);
        Assert.Equal("upn1@dollarcity.com", Assert.Single(upn.Results).Email);
    }

    [Theory]
    [InlineData(DirectoryUnavailableReason.Unreachable)]
    [InlineData(DirectoryUnavailableReason.Timeout)]
    public async Task Short_query_is_rejected_before_directory_and_outages_map_to_one_code(DirectoryUnavailableReason reason)
    {
        var directory = new FakeCorporateDirectory([]);
        directory.MakeUnavailable(reason);
        var service = new ProfileApproverAssignments(null!, directory, null!, null!, null!, null!);
        var shortQuery = await Assert.ThrowsAsync<ProfileApproverValidationException>(() => service.SearchAsync(" a ", default));
        Assert.Equal("QUERY_TOO_SHORT", shortQuery.Code);
        var unavailable = await Assert.ThrowsAsync<ServiceUnavailableException>(() => service.SearchAsync(" approver ", default));
        Assert.Equal("DIRECTORY_UNAVAILABLE", unavailable.Code);
    }
}
