using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AccessQr.Api;
using AccessQr.Audit.Persistence;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using DotNet.Testcontainers.Builders;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class IdentityAccessTests(BackendFixtures fixtures)
{
    private static readonly string[] Employees =
    [
        "sysadmin@dollarcity.com", "bo.limited@dollarcity.com", "building.admin@dollarcity.com",
        "dc.host@dollarcity.com", "approver.main@dollarcity.com", "approver.backup@dollarcity.com",
        "dual.role@dollarcity.com", "no.role@dollarcity.com", "inactive.user@dollarcity.com",
        "ad.disabled@dollarcity.com"
    ];

    private static readonly string[] DefaultRealmRoles = ["default-roles-accessqr", "offline_access", "uma_authorization"];

    private KeycloakFixture Keycloak => fixtures.Keycloak;

    [Fact]
    public async Task Fresh_Keycloak_imports_both_realms_with_the_configured_clients_policies_and_no_business_roles()
    {
        using var admin = await Keycloak.CreateAdminClientAsync();
        var realm = await admin.GetFromJsonAsync<JsonElement>("accessqr");
        Assert.Equal(300, realm.GetProperty("accessTokenLifespan").GetInt32());
        Assert.Equal(1800, realm.GetProperty("ssoSessionIdleTimeout").GetInt32());
        Assert.Equal(28800, realm.GetProperty("ssoSessionMaxLifespan").GetInt32());
        Assert.Equal(0, realm.GetProperty("clientSessionMaxLifespan").GetInt32());
        Assert.Equal(7, realm.GetProperty("failureFactor").GetInt32());
        Assert.Equal("es", realm.GetProperty("defaultLocale").GetString());
        Assert.True(realm.GetProperty("eventsEnabled").GetBoolean());
        Assert.Equal("mailpit", realm.GetProperty("smtpServer").GetProperty("host").GetString());
        var policy = realm.GetProperty("passwordPolicy").GetString()!;
        foreach (var rule in new[] { "length(10)", "upperCase(1)", "digits(1)", "passwordBlacklist(banned-words.txt)",
                     "passwordHistory(6)", "notUsername", "forceExpiredPasswordChange(90)" })
            Assert.Contains(rule, policy, StringComparison.Ordinal);

        var clients = await admin.GetFromJsonAsync<JsonElement[]>("accessqr/clients");
        foreach (var id in new[] { "accessqr-backoffice", "accessqr-webapp" })
        {
            var client = clients!.Single(c => c.GetProperty("clientId").GetString() == id);
            Assert.True(client.GetProperty("publicClient").GetBoolean());
            Assert.Equal("S256", client.GetProperty("attributes").GetProperty("pkce.code.challenge.method").GetString());
        }
        Assert.Contains(clients!, c => c.GetProperty("clientId").GetString() == "accessqr-api");

        var provider = await admin.GetFromJsonAsync<JsonElement>("accessqr/identity-provider/instances/microsoft");
        Assert.Equal("oidc", provider.GetProperty("providerId").GetString());
        Assert.True(provider.GetProperty("trustEmail").GetBoolean());

        var roles = await admin.GetFromJsonAsync<JsonElement[]>("accessqr/roles");
        Assert.Equal(DefaultRealmRoles, roles!.Select(r => r.GetProperty("name").GetString()).Order());
        Assert.Empty((await admin.GetFromJsonAsync<JsonElement[]>("accessqr/groups"))!);
        Assert.Equal("microsoft", (await admin.GetFromJsonAsync<JsonElement>("microsoft")).GetProperty("realm").GetString());
    }

    [Fact]
    public async Task Every_test_user_signs_in_once_with_the_expected_claims()
    {
        foreach (var email in Employees)
        {
            var claims = KeycloakFixture.Claims((await Keycloak.SignInEmployeeAsync(email)).Token);
            AssertCommonClaims(claims, email);
            Assert.Equal("microsoft", claims.GetProperty("identity_provider").GetString());
            Assert.False(claims.TryGetProperty("mfa_verified", out _));
        }

        foreach (var (email, password, otp) in new[]
                 {
                     ("tenant.admin@example.com", Keycloak.TenantAdminPassword, Keycloak.TenantAdminOtpSecret),
                     ("ext.host@example.com", Keycloak.ExtHostPassword, Keycloak.ExtHostOtpSecret)
                 })
        {
            var claims = KeycloakFixture.Claims((await Keycloak.SignInAsync(email, password, otp)).Token);
            AssertCommonClaims(claims, email);
            Assert.True(claims.GetProperty("mfa_verified").GetBoolean());
            Assert.False(claims.TryGetProperty("identity_provider", out _));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Password_reset_requires_a_new_WebApp_sign_in_with_otp(bool hasOtp)
    {
        var email = $"reset-{Guid.NewGuid():N}@example.com";
        var oldPassword = KeycloakFixture.NewPassword();
        using var admin = await Keycloak.CreateAdminClientAsync();
        using var create = await admin.PostAsJsonAsync("accessqr/users", new
        {
            username = email, email, firstName = "Test", lastName = "Reset", enabled = true, emailVerified = true,
            credentials = new[] { new { type = "password", value = oldPassword, temporary = false } }
        });
        create.EnsureSuccessStatusCode();
        string? otpSecret = null;
        if (hasOtp)
        {
            var (enrollment, secret) = await Keycloak.EnrollWebAppOtpAsync(email, oldPassword);
            Assert.True(enrollment.AccessToken is not null, "Precondition: user enrolled OTP.");
            otpSecret = secret;
        }

        using var browser = new KeycloakBrowser();
        var newPassword = KeycloakFixture.NewPassword();
        var reset = await Keycloak.ResetWebAppPasswordAsync(browser, email, newPassword);
        Assert.True(reset.Code is null, "Password recovery must not issue an authorization code.");

        var afterReset = await Keycloak.SignInAsync(browser, email, newPassword, otpSecret: null,
            clientId: KeycloakFixture.WebAppClient, handleChallenge: step =>
            {
                if (otpSecret is not null)
                {
                    Assert.True(step.Page.Contains("name=\"otp\"", StringComparison.Ordinal),
                        "User with an enrolled factor must reach the OTP challenge.");
                    return new() { ["otp"] = KeycloakFixture.Totp(otpSecret) };
                }

                var secret = KeycloakBrowser.ReadOtpSetupSecret(step.Page);
                return new() { ["totpSecret"] = secret, ["totp"] = KeycloakFixture.Totp(secret) };
            });
        Assert.True(afterReset.AccessToken is not null, "Password and OTP must complete the new sign-in.");
        Assert.True(KeycloakFixture.Claims(afterReset.Token).GetProperty("mfa_verified").GetBoolean());
    }

    [Fact]
    public async Task Backoffice_RP_initiated_logout_revokes_the_browser_sessions_refresh_token()
    {
        using var browser = new KeycloakBrowser();
        var session = await Keycloak.SignInAsync(browser, "sysadmin@dollarcity.com",
            Keycloak.MicrosoftUserPassword, otpSecret: null, idpHint: "microsoft");
        Assert.NotNull(session.IdToken);
        Assert.NotNull(session.RefreshToken);

        const string callback = "http://localhost:5173/";
        const string oidcPath = "realms/accessqr/protocol/openid-connect/";
        var logout = new Uri(Keycloak.BaseUrl, oidcPath + "logout?" +
            $"id_token_hint={Uri.EscapeDataString(session.IdToken)}" +
            $"&post_logout_redirect_uri={Uri.EscapeDataString(callback)}&state=backoffice-logout");
        var result = await browser.FollowAsync(HttpMethod.Get, logout, null, callback);
        Assert.Equal(callback + "?state=backoffice-logout", result.Url.AbsoluteUri);

        using var http = new HttpClient();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = KeycloakFixture.BackofficeClient,
            ["refresh_token"] = session.RefreshToken
        });
        using var response = await http.PostAsync(new Uri(Keycloak.BaseUrl, oidcPath + "token"), form);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("invalid_grant", error.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData(KeycloakFixture.BackofficeClient)]
    [InlineData(KeycloakFixture.WebAppClient)]
    public async Task Refresh_is_refused_after_the_maximum_session_lifespan(string clientId)
    {
        const int shortLifespan = 10;
        using var admin = await Keycloak.CreateAdminClientAsync();
        try
        {
            await UpdateRealmAsync(admin, new { ssoSessionMaxLifespan = shortLifespan });
            var session = await SignInThroughAsync(clientId);
            Assert.NotNull(session.RefreshToken);

            using var http = new HttpClient();
            async Task<HttpResponseMessage> RefreshAsync(string refreshToken)
            {
                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = clientId,
                    ["refresh_token"] = refreshToken
                });
                return await http.PostAsync(new Uri(Keycloak.BaseUrl, "realms/accessqr/protocol/openid-connect/token"), form);
            }

            using var renewed = await RefreshAsync(session.RefreshToken);
            Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
            var tokens = await renewed.Content.ReadFromJsonAsync<JsonElement>();
            var refreshToken = tokens.GetProperty("refresh_token").GetString();
            Assert.NotNull(refreshToken);

            await Task.Delay(TimeSpan.FromSeconds(shortLifespan + 1));

            using var expired = await RefreshAsync(refreshToken);
            Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);
            var error = await expired.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("invalid_grant", error.GetProperty("error").GetString());
        }
        finally
        {
            await UpdateRealmAsync(admin, new { ssoSessionMaxLifespan = 28800 });
        }
    }

    [Fact]
    public async Task Brokered_sign_in_links_an_existing_local_account_by_email_instead_of_creating_another()
    {
        using var admin = await Keycloak.CreateAdminClientAsync();
        const string email = "linked.employee@dollarcity.com";
        await CreateUserAsync(admin, "accessqr", email, KeycloakFixture.NewPassword());
        await CreateUserAsync(admin, "microsoft", email, Keycloak.MicrosoftUserPassword);

        var claims = KeycloakFixture.Claims((await Keycloak.SignInEmployeeAsync(email)).Token);

        var users = await admin.GetFromJsonAsync<JsonElement[]>($"accessqr/users?email={email}&exact=true");
        var user = Assert.Single(users!);
        Assert.Equal(user.GetProperty("id").GetString(), claims.GetProperty("sub").GetString());
    }

    [Fact]
    public async Task Password_policy_refuses_short_and_banned_passwords_and_seven_failures_lock_the_account()
    {
        using var admin = await Keycloak.CreateAdminClientAsync();
        var email = $"policy.{Guid.NewGuid():N}@example.com";
        var password = KeycloakFixture.NewPassword();
        var id = await CreateUserAsync(admin, "accessqr", email, password);

        foreach (var refused in new[] { "Short1!a", "DOLLARCITY1!", "Xdollarcity9!", "Nospecial2026X", "Valid#Pass2026x" })
        {
            using var response = await admin.PutAsJsonAsync($"accessqr/users/{id}/reset-password",
                new { type = "password", value = refused, temporary = false });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        using (var reused = await admin.PutAsJsonAsync($"accessqr/users/{id}/reset-password",
                   new { type = "password", value = password, temporary = false }))
            Assert.Equal(HttpStatusCode.BadRequest, reused.StatusCode);

        for (var attempt = 0; attempt < 7; attempt++)
            Assert.Null((await Keycloak.SignInAsync(email, "Wrong.Password1", otpSecret: null)).AccessToken);
        Assert.Null((await Keycloak.SignInAsync(email, password, otpSecret: null)).AccessToken);

        var status = await admin.GetFromJsonAsync<JsonElement>($"accessqr/attack-detection/brute-force/users/{id}");
        Assert.True(status.GetProperty("disabled").GetBoolean());
    }

    [Fact]
    public async Task An_existing_realm_is_left_untouched_when_Keycloak_starts_again()
    {
        await using var data = new VolumeBuilder().WithName($"accessqr-keycloak-test-{Guid.NewGuid():N}").Build();
        await data.CreateAsync();

        await using (var first = await Keycloak.StartWithDataAsync(data))
        {
            using var admin = await Keycloak.CreateAdminClientAsync(new Uri(first.GetBaseAddress()));
            await SetDisplayNameAsync(admin, "Changed by the test");
            await first.StopAsync();
        }

        await using var second = await Keycloak.StartWithDataAsync(data);
        using var restarted = await Keycloak.CreateAdminClientAsync(new Uri(second.GetBaseAddress()));
        var realm = await restarted.GetFromJsonAsync<JsonElement>("accessqr");
        Assert.Equal("Changed by the test", realm.GetProperty("displayName").GetString());
        var (logs, _) = await second.GetLogsAsync();
        Assert.Contains("Realm 'accessqr' already exists. Import skipped", logs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Seed_creates_the_twelve_catalog_users_with_their_roles_and_states()
    {
        await using var app = await StartBackendAsync(fixtures.NewDatabase());
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var users = await db.Users.Include(u => u.Roles).ToListAsync();
        var roles = await db.BackofficeRoles.ToDictionaryAsync(r => r.Id, r => r);

        Assert.Equal(12, users.Count);
        Assert.All(users, user => Assert.Equal(7, user.Id.Version));
        Assert.Equal(UserStatus.Inactive, users.Single(u => u.Email == "inactive.user@dollarcity.com").Status);
        Assert.All(users.Where(u => u.Email != "inactive.user@dollarcity.com"), u => Assert.Equal(UserStatus.Active, u.Status));
        Assert.Equal(["Administrador del Sistema"], RoleNames("sysadmin@dollarcity.com"));
        Assert.True(roles.Values.Single(r => r.Name == "Administrador del Sistema").IsProtected);
        Assert.Equal(["Consulta de catálogos e historial"], RoleNames("bo.limited@dollarcity.com"));
        Assert.Single(RoleNames("dual.role@dollarcity.com"));
        Assert.Empty(RoleNames("no.role@dollarcity.com"));
        Assert.Equal(UserOrigin.External, users.Single(u => u.Email == "tenant.admin@example.com").Origin);
        Assert.All(users.Where(u => u.Roles.Count > 0), u => Assert.Matches("^[0-9]{4}$", u.BusinessCode!));

        Assert.Equal(15, await db.Set<AuditRecord>().CountAsync(a => a.Action == "seed" &&
            a.Actor == AuditChange.SystemActor && (a.EntityType == nameof(User) || a.EntityType == nameof(BackofficeRole))));

        await app.Services.SeedAccessQrAsync();
        Assert.Equal(12, await db.Users.CountAsync());
        Assert.Equal(15, await db.Set<AuditRecord>().CountAsync(a => a.Action == "seed" &&
            (a.EntityType == nameof(User) || a.EntityType == nameof(BackofficeRole))));

        string[] RoleNames(string email) =>
            users.Single(u => u.Email == email).Roles.Select(link => roles[link.RoleId].Name).ToArray();
    }

    private static readonly string[] LimitedPermissions =
    [
        "CATALOGS:READ_BUILDINGS", "CATALOGS:READ_HIKCENTRAL_PROFILES",
        "HISTORY:READ_LOGIN_HISTORY", "HISTORY:READ_QR_HISTORY", "HISTORY:READ_APPROVAL_HISTORY"
    ];

    [Fact]
    public async Task Permission_catalog_and_seeded_roles_match_the_backoffice_matrix()
    {
        await using var app = await StartBackendAsync(fixtures.NewDatabase());
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        await app.Services.SeedAccessQrAsync();
        var catalog = await db.Permissions.OrderBy(p => p.Module.Order).ThenBy(p => p.Order)
            .Select(p => p.Module.Code + ":" + p.Action).ToArrayAsync();
        string[] lifecycle = ["READ", "CREATE", "UPDATE", "ACTIVATE", "DEACTIVATE", "ARCHIVE", "UNARCHIVE"];
        string[] expected =
        [
            .. lifecycle.Select(action => $"ROLES_ADMINISTRATION:{action}"),
            .. lifecycle.Select(action => $"USERS_ADMINISTRATION:{action}"),
            .. lifecycle.Take(3).Select(action => $"BUILDING_ADMINS_ADMINISTRATION:{action}"),
            "VISIT_FORM_CONFIGURATION:READ", "VISIT_FORM_CONFIGURATION:UPDATE",
            "CATALOGS:READ_BUILDINGS", "CATALOGS:UPDATE_BUILDINGS", "CATALOGS:READ_HIKCENTRAL_PROFILES",
            "CATALOGS:UPDATE_HIKCENTRAL_PROFILES", "CATALOGS:ASSIGN_AREA_HIKCENTRAL_PROFILES",
            "HISTORY:READ_LOGIN_HISTORY", "HISTORY:READ_QR_HISTORY", "HISTORY:READ_APPROVAL_HISTORY"
        ];
        Assert.Equal(expected, catalog);
        Assert.Equal(6, await db.PermissionModules.CountAsync());

        using var client = app.GetTestClient();
        var admin = await ReadPermissionsAsync(client, (await Keycloak.SignInEmployeeAsync("sysadmin@dollarcity.com")).Token);
        Assert.Equal(expected, admin.Permissions);
        Assert.True(admin.HasHierarchicalProtection);
        Assert.Equal(300, admin.Cache.TtlSeconds);
        Assert.Equal(admin.GeneratedAt.AddMinutes(5), admin.Cache.ExpiresAt);
        Assert.Equal(TimeSpan.Zero, admin.GeneratedAt.Offset);

        var limited = await ReadPermissionsAsync(client, (await Keycloak.SignInEmployeeAsync("bo.limited@dollarcity.com")).Token);
        Assert.Equal(LimitedPermissions, limited.Permissions);
        Assert.Equal(["CATALOGS", "HISTORY"], limited.Modules.Select(module => module.Code));
        Assert.Equal(["READ_BUILDINGS", "READ_HIKCENTRAL_PROFILES"], limited.Modules[0].Actions);
        Assert.False(limited.HasHierarchicalProtection);

        var noRole = await ReadPermissionsAsync(client, (await Keycloak.SignInEmployeeAsync("no.role@dollarcity.com")).Token);
        Assert.Empty(noRole.Roles);
        Assert.Empty(noRole.Permissions);
        Assert.Empty(noRole.Modules);
        Assert.NotEqual(admin.UserId, limited.UserId);
        Assert.NotEqual(limited.UserId, noRole.UserId);
        await AssertErrorAsync(await RequestPermissionsAsync(client, null), HttpStatusCode.Unauthorized, "TOKEN_MISSING");
        await AssertErrorAsync(await RequestPermissionsAsync(client, "invalid-token"), HttpStatusCode.Unauthorized, "INVALID_TOKEN");
    }

    [Fact]
    public async Task Effective_permissions_deduplicate_grants_require_the_base_action_and_evict_by_role_or_user()
    {
        await using var app = await StartBackendAsync(fixtures.NewDatabase());
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var custom = new BackofficeRole("A Test", "", RoleStatus.Active, false, DateTimeOffset.UnixEpoch);
        var inactive = new BackofficeRole("Inactive Test", "", RoleStatus.Inactive, false, DateTimeOffset.UnixEpoch);
        var user = await db.Users.Include(u => u.Roles).SingleAsync(u => u.Email == "dual.role@dollarcity.com");
        var other = await db.Users.SingleAsync(u => u.Email == "no.role@dollarcity.com");
        user.AssignRole(custom);
        other.AssignRole(inactive);
        db.BackofficeRoles.AddRange(custom, inactive);
        var rules = await db.Permissions.Where(p => p.Module.Code == "USERS_ADMINISTRATION" ||
            (p.Module.Code == "CATALOGS" && p.Action == "READ_BUILDINGS")).ToListAsync();
        var buildings = rules.Single(p => p.Action == "READ_BUILDINGS");
        var update = rules.Single(p => p.Action == "UPDATE");
        var read = rules.Single(p => p.Action == "READ");
        db.RolePermissions.AddRange(new RolePermission(custom.Id, buildings.Id), new RolePermission(custom.Id, update.Id),
            new RolePermission(inactive.Id, read.Id));
        await db.SaveChangesAsync();

        using var client = app.GetTestClient();
        var token = (await Keycloak.SignInEmployeeAsync(user.Email)).Token;
        var otherToken = (await Keycloak.SignInEmployeeAsync(other.Email)).Token;
        var first = await ReadPermissionsAsync(client, token);
        Assert.Equal(LimitedPermissions, first.Permissions);
        Assert.Equal(["A Test", "Supervisor de accesos"], first.Roles.Select(role => role.Name));
        Assert.Empty((await ReadPermissionsAsync(client, otherToken)).Permissions);

        db.RolePermissions.Add(new RolePermission(custom.Id, read.Id));
        await db.SaveChangesAsync();
        Assert.Equal(first.GeneratedAt, (await ReadPermissionsAsync(client, token)).GeneratedAt);
        var eviction = scope.ServiceProvider.GetRequiredService<PermissionCacheEviction>();
        await eviction.EvictAsync(new PermissionChange.Role(custom.Id));
        var refreshed = await ReadPermissionsAsync(client, token);
        Assert.Equal(["USERS_ADMINISTRATION:READ", "USERS_ADMINISTRATION:UPDATE", .. LimitedPermissions],
            refreshed.Permissions);

        db.RolePermissions.Remove(await db.RolePermissions.SingleAsync(p => p.RoleId == custom.Id && p.PermissionId == read.Id));
        await db.SaveChangesAsync();
        await eviction.EvictAsync(new PermissionChange.User(user.Id));
        Assert.Equal(LimitedPermissions, (await ReadPermissionsAsync(client, token)).Permissions);
    }

    [Theory]
    [InlineData(KeycloakFixture.BackofficeClient)]
    [InlineData(KeycloakFixture.WebAppClient)]
    public async Task Session_and_permissions_reject_an_expired_access_token(string clientId)
    {
        const int shortLifespan = 10;
        await using var app = await StartBackendAsync(fixtures.NewDatabase());
        using var client = app.GetTestClient();
        using var admin = await Keycloak.CreateAdminClientAsync();
        try
        {
            await UpdateRealmAsync(admin, new { accessTokenLifespan = shortLifespan });
            var token = (await SignInThroughAsync(clientId)).Token;
            var claims = KeycloakFixture.Claims(token);
            var expiry = claims.GetProperty("exp").GetInt64();
            Assert.Equal(shortLifespan, expiry - claims.GetProperty("iat").GetInt64());

            using var session = await StartSessionAsync(client, token);
            using var permissions = await RequestPermissionsAsync(client, token);
            Assert.Equal(HttpStatusCode.OK, session.StatusCode);
            Assert.Equal(HttpStatusCode.OK, permissions.StatusCode);

            var remaining = DateTimeOffset.FromUnixTimeSeconds(expiry + 1) - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining);

            using var expiredSession = await StartSessionAsync(client, token);
            using var expiredPermissions = await RequestPermissionsAsync(client, token);
            await AssertErrorAsync(expiredSession, HttpStatusCode.Unauthorized, "INVALID_TOKEN");
            await AssertErrorAsync(expiredPermissions, HttpStatusCode.Unauthorized, "INVALID_TOKEN");
        }
        finally
        {
            await UpdateRealmAsync(admin, new { accessTokenLifespan = 300 });
        }
    }

    [Fact]
    public async Task Session_links_a_seeded_user_by_email_and_records_the_sign_in()
    {
        var token = (await Keycloak.SignInEmployeeAsync("sysadmin@dollarcity.com")).Token;
        await using var app = await StartBackendAsync(fixtures.NewDatabase());
        using var client = app.GetTestClient();

        var first = await StartSessionAsync(client, token);
        var second = await StartSessionAsync(client, token);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var user = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Sara", user.GetProperty("givenName").GetString());
        Assert.Equal(user.GetProperty("id").GetString(),
            (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString());
        await using var scope = app.Services.CreateAsyncScope();
        var stored = await scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>().Users
            .SingleAsync(u => u.Email == "sysadmin@dollarcity.com");
        var subject = KeycloakFixture.Claims(token).GetProperty("sub").GetString();
        Assert.Equal(subject, stored.KeycloakId);
        Assert.NotNull(stored.LastLoginAt);
        var link = await scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>().Set<AuditRecord>()
            .SingleAsync(a => a.EntityId == stored.Id.ToString() && a.Action != "seed");
        Assert.Equal(("link-keycloak", subject), (link.Action, link.Actor));
    }

    [Fact]
    public async Task Session_provisions_an_unknown_employee_once_as_active_without_role_or_code()
    {
        const string email = "nuevo.empleado@dollarcity.com";
        using (var admin = await Keycloak.CreateAdminClientAsync())
            await CreateUserAsync(admin, "microsoft", email, Keycloak.MicrosoftUserPassword);
        var token = (await Keycloak.SignInEmployeeAsync(email)).Token;
        await using var app = await StartBackendAsync(fixtures.NewDatabase());
        using var client = app.GetTestClient();

        var responses = await Task.WhenAll(StartSessionAsync(client, token), StartSessionAsync(client, token));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        await using var scope = app.Services.CreateAsyncScope();
        var user = await scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>().Users
            .Include(u => u.Roles).SingleAsync(u => u.Email == email);
        Assert.Equal((UserOrigin.Dollarcity, UserStatus.Active), (user.Origin, user.Status));
        Assert.Null(user.BusinessCode);
        Assert.Empty(user.Roles);
        var actions = await scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>().Set<AuditRecord>()
            .Where(a => a.EntityId == user.Id.ToString()).Select(a => a.Action).OrderBy(a => a).ToListAsync();
        Assert.Equal(["link-keycloak", "provision"], actions);
    }

    [Fact]
    public async Task Session_rejects_missing_and_tampered_tokens()
    {
        var token = (await Keycloak.SignInEmployeeAsync("no.role@dollarcity.com")).Token;
        await using var app = await StartBackendAsync(fixtures.NewDatabase());
        using var client = app.GetTestClient();
        var tampered = token[..^4] + (token[^4] == 'A' ? "BBBB" : "AAAA");

        var missing = await StartSessionAsync(client, null);
        var invalid = await StartSessionAsync(client, tampered);

        await AssertErrorAsync(missing, HttpStatusCode.Unauthorized, "TOKEN_MISSING");
        await AssertErrorAsync(invalid, HttpStatusCode.Unauthorized, "INVALID_TOKEN");
        Assert.Equal("Bearer", missing.Headers.WwwAuthenticate.ToString());
        Assert.Equal("Bearer error=\"invalid_token\"", invalid.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task WebApp_password_only_token_requires_mfa_before_user_resolution_and_writes_no_login()
    {
        var token = await GetPasswordOnlyWebAppTokenAsync();
        var claims = KeycloakFixture.Claims(token);
        Assert.Equal(KeycloakFixture.WebAppClient, claims.GetProperty("azp").GetString());
        Assert.False(claims.TryGetProperty("mfa_verified", out _));
        Assert.False(claims.TryGetProperty("identity_provider", out _));

        var connectionString = fixtures.NewDatabase();
        await using var app = await StartBackendAsync(connectionString);
        using var client = app.GetTestClient();

        using var session = await StartSessionAsync(client, token);
        var error = await AssertErrorAsync(session, HttpStatusCode.Unauthorized, "MFA_REQUIRED");
        Assert.Equal("Debe iniciar sesión para continuar.", error.Message);
        Assert.Null(error.Field);
        using var permissions = await RequestPermissionsAsync(client, token);
        await AssertErrorAsync(permissions, HttpStatusCode.Unauthorized, "MFA_REQUIRED");
        await using (var scope = app.Services.CreateAsyncScope())
            Assert.False(await scope.ServiceProvider.GetRequiredService<AuditDbContext>().LoginRecords.AnyAsync());

        var database = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
        var master = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString;
        await SetDatabaseStateAsync(master, database, "OFFLINE WITH ROLLBACK IMMEDIATE");
        try
        {
            using var offlineSession = await StartSessionAsync(client, token);
            await AssertErrorAsync(offlineSession, HttpStatusCode.Unauthorized, "MFA_REQUIRED");
        }
        finally
        {
            await SetDatabaseStateAsync(master, database, "ONLINE");
            await WaitUntilReachableAsync(connectionString);
        }
    }

    [Fact]
    public async Task WebApp_brokered_employee_does_not_require_the_Keycloak_mfa_claim()
    {
        var token = (await Keycloak.SignInEmployeeAsync("building.admin@dollarcity.com",
            clientId: KeycloakFixture.WebAppClient)).Token;
        var claims = KeycloakFixture.Claims(token);
        Assert.Equal("microsoft", claims.GetProperty("identity_provider").GetString());
        Assert.False(claims.TryGetProperty("mfa_verified", out _));

        await using var app = await StartBackendAsync(fixtures.NewDatabase());
        using var client = app.GetTestClient();
        using var session = await StartSessionAsync(client, token);
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
    }

    [Fact]
    public async Task Session_answers_503_when_the_database_is_unavailable()
    {
        var token = (await Keycloak.SignInEmployeeAsync("dual.role@dollarcity.com")).Token;
        var connectionString = fixtures.NewDatabase();
        await using var app = await StartBackendAsync(connectionString);
        using var client = app.GetTestClient();
        var database = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
        var master = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString;
        await SetDatabaseStateAsync(master, database, "OFFLINE WITH ROLLBACK IMMEDIATE");
        try
        {
            SqlConnection.ClearAllPools();
            var error = await AssertErrorAsync(await StartSessionAsync(client, token), HttpStatusCode.ServiceUnavailable,
                "USER_RESOLUTION_UNAVAILABLE");
            Assert.Equal("No fue posible resolver su usuario. Intente de nuevo.", error.Message);
        }
        finally
        {
            await SetDatabaseStateAsync(master, database, "ONLINE");
            await WaitUntilReachableAsync(connectionString);
        }
    }

    private static async Task WaitUntilReachableAsync(string connectionString)
    {
        for (var attempt = 1; ; attempt++)
        {
            SqlConnection.ClearAllPools();
            try
            {
                await using var connection = new SqlConnection(connectionString);
                await connection.OpenAsync();
                return;
            }
            catch (SqlException) when (attempt < 20)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250));
            }
        }
    }

    private static async Task SetDatabaseStateAsync(string master, string database, string state)
    {
        await using var connection = new SqlConnection(master);
        await connection.OpenAsync();
        await using var command = new SqlCommand($"ALTER DATABASE [{database}] SET {state}", connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task SetDisplayNameAsync(HttpClient admin, string displayName)
    {
        var realm = JsonNode.Parse(await admin.GetStringAsync("accessqr"))!;
        realm["displayName"] = displayName;
        using var update = await admin.PutAsync("accessqr",
            new StringContent(realm.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
        update.EnsureSuccessStatusCode();
    }

    private static async Task UpdateRealmAsync<T>(HttpClient admin, T settings)
    {
        using var update = await admin.PutAsJsonAsync("accessqr", settings);
        update.EnsureSuccessStatusCode();
    }

    private async Task<string> GetPasswordOnlyWebAppTokenAsync()
    {
        const string alias = "test-password-only";
        const string flowsPath = "accessqr/authentication/flows";
        using var admin = await Keycloak.CreateAdminClientAsync();
        var clients = await admin.GetFromJsonAsync<JsonElement[]>($"accessqr/clients?clientId={KeycloakFixture.WebAppClient}");
        var client = Assert.Single(clients!);
        var clientPath = $"accessqr/clients/{client.GetProperty("id").GetString()}";
        using var copy = await admin.PostAsJsonAsync($"{flowsPath}/direct%20grant/copy", new { newName = alias });
        copy.EnsureSuccessStatusCode();
        var flowId = copy.Headers.Location!.Segments[^1];
        try
        {
            var executionsPath = $"{flowsPath}/{alias}/executions";
            var executions = await admin.GetFromJsonAsync<JsonElement[]>(executionsPath);
            var otpFlow = Assert.Single(executions!, execution =>
                execution.TryGetProperty("authenticationFlow", out var isFlow) && isFlow.GetBoolean());
            using var disableOtp = await admin.PutAsJsonAsync(executionsPath, new
            {
                id = otpFlow.GetProperty("id").GetString(),
                requirement = "DISABLED"
            });
            disableOtp.EnsureSuccessStatusCode();
            using var enableGrant = await admin.PutAsJsonAsync(clientPath, new
            {
                directAccessGrantsEnabled = true,
                authenticationFlowBindingOverrides = new { direct_grant = flowId }
            });
            enableGrant.EnsureSuccessStatusCode();

            using var http = new HttpClient();
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = KeycloakFixture.WebAppClient,
                ["username"] = "tenant.admin@example.com",
                ["password"] = Keycloak.TenantAdminPassword,
                ["scope"] = "openid"
            });
            using var response = await http.PostAsync($"{Keycloak.Authority}/protocol/openid-connect/token", form);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            return result.GetProperty("access_token").GetString()!;
        }
        finally
        {
            using var restore = await admin.PutAsJsonAsync(clientPath, new
            {
                directAccessGrantsEnabled = false,
                authenticationFlowBindingOverrides = new { direct_grant = "" }
            });
            restore.EnsureSuccessStatusCode();
            using var delete = await admin.DeleteAsync($"{flowsPath}/{flowId}");
            delete.EnsureSuccessStatusCode();
        }
    }

    private Task<SignInAttempt> SignInThroughAsync(string clientId) =>
        clientId == KeycloakFixture.WebAppClient
            ? Keycloak.SignInAsync("tenant.admin@example.com", Keycloak.TenantAdminPassword,
                Keycloak.TenantAdminOtpSecret, clientId: clientId)
            : Keycloak.SignInEmployeeAsync("sysadmin@dollarcity.com", clientId: clientId);

    private Task<WebApplication> StartBackendAsync(string connectionString) =>
        BackendHost.StartAsync(connectionString, settings: new Dictionary<string, string?>
        {
            ["Auth:Authority"] = Keycloak.Authority
        });

    private static Task<HttpResponseMessage> StartSessionAsync(HttpClient client, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/session");
        request.Headers.AcceptLanguage.ParseAdd("es");
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> RequestPermissionsAsync(HttpClient client, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/me/permissions");
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client.SendAsync(request);
    }

    private static async Task<EffectivePermissions> ReadPermissionsAsync(HttpClient client, string token)
    {
        using var response = await RequestPermissionsAsync(client, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<EffectivePermissions>())!;
    }

    private static async Task<ApiError> AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ApiError>();
        Assert.Equal(code, error!.Error);
        return error;
    }

    private static void AssertCommonClaims(JsonElement claims, string email)
    {
        Assert.Equal(email, claims.GetProperty("email").GetString());
        Assert.Equal(KeycloakFixture.BackofficeClient, claims.GetProperty("azp").GetString());
        var audience = claims.GetProperty("aud");
        Assert.Contains("accessqr-api", audience.ValueKind == JsonValueKind.Array
            ? audience.EnumerateArray().Select(a => a.GetString())
            : [audience.GetString()]);
        Assert.False(claims.TryGetProperty("roles", out _));
        if (claims.TryGetProperty("realm_access", out var realmAccess))
            Assert.All(realmAccess.GetProperty("roles").EnumerateArray(), role => Assert.Contains(role.GetString(), DefaultRealmRoles));
    }

    private static async Task<string> CreateUserAsync(HttpClient admin, string realm, string email, string password)
    {
        using var response = await admin.PostAsJsonAsync($"{realm}/users", new
        {
            username = email,
            email,
            emailVerified = true,
            enabled = true,
            firstName = "Prueba",
            lastName = "Integración",
            credentials = new[] { new { type = "password", value = password, temporary = false } }
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return response.Headers.Location!.Segments[^1];
    }
}
