using System.Text.Json;
using System.Text.RegularExpressions;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Seed;
using Xunit;

namespace AccessQr.UnitTests;

public sealed partial class TestUserCatalogTests
{
    private static readonly string Root = RepositoryRoot();

    [Fact]
    public void Employees_are_the_same_in_the_fake_directory_the_Microsoft_realm_and_the_seed()
    {
        var directory = Read("seed/directory-users.json").EnumerateArray()
            .Select(u => (Email: u.GetProperty("mail").GetString()!, u.GetProperty("givenName").GetString(),
                u.GetProperty("surname").GetString()))
            .OrderBy(u => u.Email).ToList();
        var microsoft = Read("keycloak/realms/microsoft-realm.json").GetProperty("users").EnumerateArray()
            .Select(u => (Email: u.GetProperty("email").GetString()!, u.GetProperty("firstName").GetString(),
                u.GetProperty("lastName").GetString()))
            .OrderBy(u => u.Email).ToList();
        var seed = IdentitySeed.Load(Path.Combine(Root, "seed/accessqr-seed.json"));
        var seededEmployees = seed.Users.Where(u => u.Origin == UserOrigin.Dollarcity)
            .Select(u => (u.Email, (string?)u.GivenName, (string?)u.Surname)).OrderBy(u => u.Email).ToList();

        Assert.Equal(10, directory.Count);
        Assert.Equal(directory, microsoft);
        Assert.Equal(directory, seededEmployees);
    }

    [Fact]
    public void External_users_are_local_accounts_of_accessqr_with_a_preset_one_time_code_and_seed_rows()
    {
        var local = Read("keycloak/realms/accessqr-realm.json").GetProperty("users").EnumerateArray()
            .Where(u => !u.TryGetProperty("serviceAccountClientId", out _))
            .ToList();
        var seed = IdentitySeed.Load(Path.Combine(Root, "seed/accessqr-seed.json"));

        Assert.Equal(["ext.host@example.com", "tenant.admin@example.com"],
            local.Select(u => u.GetProperty("email").GetString()).Order());
        Assert.All(local, user => Assert.Equal(["otp", "password"],
            user.GetProperty("credentials").EnumerateArray().Select(c => c.GetProperty("type").GetString()).Order()));
        Assert.Equal(local.Select(u => u.GetProperty("email").GetString()).Order(),
            seed.Users.Where(u => u.Origin == UserOrigin.External).Select(u => u.Email).Order());
        Assert.Equal(12, seed.Users.Count);
    }

    [Fact]
    public void Seed_holds_the_required_roles_and_states()
    {
        var seed = IdentitySeed.Load(Path.Combine(Root, "seed/accessqr-seed.json"));
        SeedUser User(string email) => seed.Users.Single(u => u.Email == email);

        Assert.Equal(UserStatus.Inactive, User("inactive.user@dollarcity.com").Status);
        Assert.Equal(["Administrador del Sistema"], User("sysadmin@dollarcity.com").BackofficeRoles);
        Assert.True(seed.BackofficeRoles.Single(r => r.Name == "Administrador del Sistema").Protected);
        Assert.NotEmpty(User("dual.role@dollarcity.com").BackofficeRoles);
        Assert.NotEmpty(User("bo.limited@dollarcity.com").BackofficeRoles);
        Assert.Empty(User("no.role@dollarcity.com").BackofficeRoles);
    }

    [Fact]
    public void Seed_with_an_unknown_role_is_refused()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                {"backofficeRoles":[],"users":[{"email":"a@dollarcity.com","givenName":"A","surname":"B",
                "origin":"Dollarcity","status":"Active","backofficeRoles":["Missing"]}]}
                """);
            var error = Assert.Throws<InvalidOperationException>(() => IdentitySeed.Load(path));
            Assert.Contains("unknown role 'Missing'", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Realm_files_hold_only_placeholders_and_the_example_file_lists_every_one_without_a_value()
    {
        var realms = string.Concat(Directory.GetFiles(Path.Combine(Root, "keycloak/realms"), "*.json").Select(File.ReadAllText));
        var placeholders = Placeholder().Matches(realms).Select(m => m.Groups[1].Value).ToHashSet();
        var example = File.ReadAllLines(Path.Combine(Root, "keycloak/keycloak.env.example"))
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .Select(line => line.Split('=', 2))
            .ToDictionary(parts => parts[0], parts => parts[1]);

        Assert.Equal(placeholders.Order(), example.Keys.Order());
        Assert.All(example.Values, Assert.Empty);
        foreach (var credential in Credentials(Read("keycloak/realms/accessqr-realm.json"))
                     .Concat(Credentials(Read("keycloak/realms/microsoft-realm.json"))))
            Assert.Matches(@"^\$\{ACCESSQR_[A-Z_]+\}$", credential);
    }

    [Fact]
    public void Banned_words_file_and_password_pattern_hold_the_same_words()
    {
        var words = File.ReadAllLines(Path.Combine(Root, "keycloak/banned-words.txt")).Where(w => w.Length > 0).ToList();
        var policy = Read("keycloak/realms/accessqr-realm.json").GetProperty("passwordPolicy").GetString()!;
        var pattern = BannedPattern().Match(policy).Groups[1].Value.Split('|');

        Assert.Equal(["password", "contraseña", "usuario", "administrador", "dollarcity", "qwerty", "12345678"], words);
        Assert.Equal(words, pattern);
    }

    private static IEnumerable<string> Credentials(JsonElement realm)
    {
        foreach (var user in realm.GetProperty("users").EnumerateArray())
        {
            if (!user.TryGetProperty("credentials", out var credentials))
                continue;
            foreach (var credential in credentials.EnumerateArray())
                yield return credential.GetProperty(credential.TryGetProperty("value", out _) ? "value" : "secretData").GetString()!;
        }

        if (realm.TryGetProperty("identityProviders", out var providers))
        {
            foreach (var provider in providers.EnumerateArray())
                yield return provider.GetProperty("config").GetProperty("clientSecret").GetString()!;
        }

        foreach (var client in realm.GetProperty("clients").EnumerateArray())
        {
            if (client.TryGetProperty("secret", out var secret))
                yield return secret.GetString()!;
        }
    }

    private static JsonElement Read(string path) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, path))).RootElement.Clone();

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AccessQr.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("The Access QR repository root was not found.");
    }

    [GeneratedRegex(@"\$\{([A-Z_]+)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\(\?iu:([^)]*)\)")]
    private static partial Regex BannedPattern();
}
