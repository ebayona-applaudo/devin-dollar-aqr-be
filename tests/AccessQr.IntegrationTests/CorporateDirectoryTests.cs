using System.Text.Json;
using AccessQr.CorporateDirectory;
using AccessQr.CorporateDirectory.Fake;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class CorporateDirectoryTests(BackendFixtures sql)
{
    [Fact]
    public async Task Fake_provider_resolves_the_port_to_the_seeded_fake_directory()
    {
        await using var app = await BackendHost.StartAsync(sql.NewDatabase());

        var directory = Assert.IsType<FakeCorporateDirectory>(app.Services.GetRequiredService<ICorporateDirectory>());
        Assert.Equal(10, directory.Users.Count);
        Assert.All(directory.Users, user => Assert.EndsWith("@dollarcity.com", user.Mail));
        var found = Assert.IsType<DirectoryLookupResult.Found>(
            await directory.FindByEmailAsync("approver.main@dollarcity.com"));
        Assert.Equal(("Andrea", "Méndez", "Seguridad"), (found.User.GivenName, found.User.Surname, found.User.Department));
    }

    [Fact]
    public async Task Fake_provider_in_production_stops_the_api_naming_the_setting()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => BackendHost.StartAsync(sql.NewDatabase(), environment: Environments.Production));

        Assert.Contains("Directory:Provider", error.Message);
    }

    [Theory]
    [InlineData("sysadmin@dollarcity.com", "SYSADMIN@dollarcity.com")]
    [InlineData("sysadmin@dollarcity.com", "intruder@gmail.com")]
    public async Task Invalid_seed_stops_the_api_naming_the_entry(string first, string second)
    {
        var seed = Path.Combine(Path.GetTempPath(), $"directory-users-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(seed, JsonSerializer.Serialize(new[] { first, second }.Select((email, index) =>
            new DirectoryUser($"id-{index}", $"Usuario {index}", "Usuario", $"{index}", email, email, "Finanzas", true)),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => BackendHost.StartAsync(
            sql.NewDatabase(), settings: new Dictionary<string, string?> { ["Directory:SeedPath"] = seed }));

        Assert.Contains($"entry 1 ({second})", error.Message);
    }
}
