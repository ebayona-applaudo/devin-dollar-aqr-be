using System.Text.Json;
using AccessQr.CorporateDirectory;
using AccessQr.CorporateDirectory.Fake;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class FakeCorporateDirectoryTests
{
    internal static readonly DirectoryOptions Options = new()
    {
        EmployeeDomains = ["@dollarcity.com"],
        ApproverDomains = ["@dollarcity.com", "@camco.com.sv"]
    };

    private readonly FakeCorporateDirectory _directory =
        new(DirectorySeed.Load(DirectorySeed.ResolvePath(Options.SeedPath), Options));

    [Fact]
    public void Seed_holds_the_ten_dollarcity_employees_of_the_test_user_catalog()
    {
        Assert.Equal(new[]
        {
            "ad.disabled@dollarcity.com", "approver.backup@dollarcity.com", "approver.main@dollarcity.com",
            "bo.limited@dollarcity.com", "building.admin@dollarcity.com", "dc.host@dollarcity.com",
            "dual.role@dollarcity.com", "inactive.user@dollarcity.com", "no.role@dollarcity.com",
            "sysadmin@dollarcity.com"
        }, _directory.Users.Select(user => user.Mail).Order());
        Assert.All(_directory.Users, user => Assert.Equal(user.Mail, user.UserPrincipalName));
        Assert.Equal(new[] { "ad.disabled@dollarcity.com" },
            _directory.Users.Where(user => !user.AccountEnabled).Select(user => user.Mail));
    }

    [Theory]
    [InlineData("a")]
    [InlineData(" a ")]
    [InlineData("")]
    public async Task Search_shorter_than_two_characters_is_too_short(string query)
    {
        _directory.MakeUnavailable(DirectoryUnavailableReason.Unreachable);

        Assert.IsType<DirectorySearchResult.QueryTooShort>(await _directory.SearchAsync(query));
    }

    [Fact]
    public async Task Search_returns_matches_ordered_by_display_name_with_directory_fields()
    {
        var found = Assert.IsType<DirectorySearchResult.Found>(await _directory.SearchAsync("approver"));

        Assert.Equal(new[]
        {
            new DirectoryUser("00000000-0000-4000-8000-000000000006", "Alberto Rivas", "Alberto", "Rivas",
                "approver.backup@dollarcity.com", "approver.backup@dollarcity.com", "Seguridad", true),
            new DirectoryUser("00000000-0000-4000-8000-000000000005", "Andrea Méndez", "Andrea", "Méndez",
                "approver.main@dollarcity.com", "approver.main@dollarcity.com", "Seguridad", true)
        }, found.Users);
    }

    [Theory]
    [InlineData("martínez")]
    [InlineData("SYSADMIN")]
    [InlineData("  ra martí ")]
    public async Task Search_is_a_partial_case_insensitive_match(string query)
    {
        var found = Assert.IsType<DirectorySearchResult.Found>(await _directory.SearchAsync(query));

        Assert.Equal("sysadmin@dollarcity.com", Assert.Single(found.Users).Mail);
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("dollarcity.com")]
    public async Task Search_matches_mail_and_user_principal_name_from_the_start_like_graph(string query)
    {
        var found = Assert.IsType<DirectorySearchResult.Found>(await _directory.SearchAsync(query));

        Assert.Empty(found.Users);
    }

    [Fact]
    public async Task Search_returns_at_most_twenty_users_ordered_by_display_name()
    {
        var users = Enumerable.Range(1, 25).Reverse().Select(number => new DirectoryUser($"id-{number}",
            $"Empleado {number:D2}", "Empleado", $"{number:D2}", $"e{number}@dollarcity.com",
            $"e{number}@dollarcity.com", "Finanzas", true)).ToList();
        var directory = new FakeCorporateDirectory(users);

        var found = Assert.IsType<DirectorySearchResult.Found>(await directory.SearchAsync("empleado"));

        Assert.Equal(Enumerable.Range(1, 20).Select(number => $"Empleado {number:D2}"),
            found.Users.Select(user => user.DisplayName));
    }

    [Theory]
    [InlineData("ad.disabled@dollarcity.com", false)]
    [InlineData("AD.Disabled@DollarCity.com", false)]
    [InlineData("inactive.user@dollarcity.com", true)]
    public async Task Lookup_returns_the_user_with_its_enabled_status(string email, bool enabled)
    {
        var found = Assert.IsType<DirectoryLookupResult.Found>(await _directory.FindByEmailAsync(email));

        Assert.Equal(email, found.User.Mail, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(enabled, found.User.AccountEnabled);
    }

    [Theory]
    [InlineData("tenant.admin@example.com")]
    [InlineData("ext.host@example.com")]
    [InlineData("nobody@dollarcity.com")]
    [InlineData("sysadmin")]
    public async Task Lookup_of_an_email_outside_the_directory_is_not_found(string email) =>
        Assert.IsType<DirectoryLookupResult.NotFound>(await _directory.FindByEmailAsync(email));

    [Theory]
    [InlineData(DirectoryUnavailableReason.Unreachable)]
    [InlineData(DirectoryUnavailableReason.Timeout)]
    public async Task Unavailable_switch_reports_the_reason_instead_of_not_found(DirectoryUnavailableReason reason)
    {
        _directory.MakeUnavailable(reason);

        Assert.Equal(reason, Assert.IsType<DirectorySearchResult.Unavailable>(
            await _directory.SearchAsync("approver")).Reason);
        Assert.Equal(reason, Assert.IsType<DirectoryLookupResult.Unavailable>(
            await _directory.FindByEmailAsync("sysadmin@dollarcity.com")).Reason);
        Assert.Equal(reason, Assert.IsType<DirectoryLookupResult.Unavailable>(
            await _directory.FindByEmailAsync("nobody@dollarcity.com")).Reason);
        Assert.Equal(reason, Assert.IsType<DirectoryBatchLookupResult.Unavailable>(
            await _directory.FindByEmailsAsync(["sysadmin@dollarcity.com"])).Reason);

        _directory.MakeAvailable();
        Assert.IsType<DirectoryLookupResult.Found>(await _directory.FindByEmailAsync("sysadmin@dollarcity.com"));
    }

    [Fact]
    public async Task Enabled_switch_changes_one_account_in_process_only()
    {
        _directory.SetAccountEnabled("sysadmin@dollarcity.com", false);
        _directory.SetAccountEnabled("AD.DISABLED@dollarcity.com", true);

        Assert.False(Assert.IsType<DirectoryLookupResult.Found>(
            await _directory.FindByEmailAsync("sysadmin@dollarcity.com")).User.AccountEnabled);
        Assert.True(Assert.IsType<DirectoryLookupResult.Found>(
            await _directory.FindByEmailAsync("ad.disabled@dollarcity.com")).User.AccountEnabled);
        Assert.All(Assert.IsType<DirectorySearchResult.Found>(await _directory.SearchAsync("bo.limited")).Users,
            user => Assert.True(user.AccountEnabled));
        Assert.Throws<ArgumentException>(() => _directory.SetAccountEnabled("nobody@dollarcity.com", false));

        var reloaded = DirectorySeed.Load(DirectorySeed.ResolvePath(Options.SeedPath), Options);
        Assert.True(reloaded.Single(user => user.Mail == "sysadmin@dollarcity.com").AccountEnabled);
    }

    [Fact]
    public async Task Batch_lookup_returns_the_found_users_keyed_by_requested_email()
    {
        var found = Assert.IsType<DirectoryBatchLookupResult.Found>(await _directory.FindByEmailsAsync(
            ["DC.HOST@dollarcity.com", "ad.disabled@dollarcity.com", "tenant.admin@example.com"]));

        Assert.Equal(2, found.UsersByEmail.Count);
        Assert.Equal("Diego Castro", found.UsersByEmail["dc.host@dollarcity.com"].DisplayName);
        Assert.False(found.UsersByEmail["ad.disabled@dollarcity.com"].AccountEnabled);
    }

    [Theory]
    [InlineData("sysadmin@dollarcity.com", "Sysadmin@DollarCity.com", "duplicates mail 'Sysadmin@DollarCity.com'")]
    [InlineData("sysadmin@dollarcity.com", "someone@gmail.com", "has 'someone@gmail.com', outside Directory:EmployeeDomains")]
    [InlineData("sysadmin@dollarcity.com", "x@dollarcity.onmicrosoft.com", "has 'x@dollarcity.onmicrosoft.com'")]
    public void Seed_loader_refuses_a_duplicated_mail_or_a_foreign_domain(string first, string second, string reason)
    {
        var path = WriteSeed(first, second);

        var error = Assert.Throws<InvalidOperationException>(() => DirectorySeed.Load(path, Options));

        Assert.StartsWith($"Directory seed '{path}' entry 1 ({second}) ", error.Message);
        Assert.Contains(reason, error.Message);
    }

    [Fact]
    public void Seed_loader_accepts_approver_domains()
    {
        var path = WriteSeed("sysadmin@dollarcity.com", "approver@camco.com.sv");

        Assert.Equal(2, DirectorySeed.Load(path, Options).Count);
    }

    internal static string WriteSeed(params string[] emails)
    {
        var path = Path.Combine(Path.GetTempPath(), $"directory-users-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(emails.Select((email, index) => new DirectoryUser(
            $"id-{index}", $"Usuario {index}", "Usuario", $"{index}", email, email, "Finanzas", true)),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return path;
    }
}
