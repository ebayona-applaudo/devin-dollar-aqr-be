using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AccessQr.Audit.Commands;
using AccessQr.Audit.Persistence;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Audit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolverine;
using Xunit;
using Xunit.Abstractions;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class KeycloakEventsTests(BackendFixtures fixtures, ITestOutputHelper output)
{
    private KeycloakFixture Keycloak => fixtures.Keycloak;

    [Fact]
    public async Task External_webapp_sign_in_records_user_agent_header_and_defaults_to_unknown_when_missing()
    {
        var email = $"ua-test-{Guid.NewGuid():N}@example.com";
        var password = KeycloakFixture.NewPassword();
        using (var admin = await Keycloak.CreateAdminClientAsync())
        {
            using var create = await admin.PostAsJsonAsync("accessqr/users", new
            {
                username = email,
                email,
                firstName = "External",
                lastName = "User",
                enabled = true,
                emailVerified = true,
                credentials = new[] { new { type = "password", value = password, temporary = false } }
            });
            create.EnsureSuccessStatusCode();
        }

        var (enrollment, secret) = await Keycloak.EnrollWebAppOtpAsync(email, password);
        var tokenWithUa = Assert.IsType<string>(enrollment.AccessToken);
        Assert.True(KeycloakFixture.Claims(tokenWithUa).GetProperty("mfa_verified").GetBoolean());
        var tokenWithoutUa = (await Keycloak.SignInAsync(email, password, secret, clientId: KeycloakFixture.WebAppClient)).Token;

        await using var app = await StartBackendAsync(fixtures.NewDatabase());
        using var client = app.GetTestClient();

        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/session"))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenWithUa);
            request.Headers.TryAddWithoutValidation("User-Agent", "Test-Agent/1.0");
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/session"))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenWithoutUa);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        await using var scope = app.Services.CreateAsyncScope();
        var records = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().LoginRecords
            .AsNoTracking().OrderBy(r => r.OccurredAtUtc).ToListAsync();
        Assert.Equal(2, records.Count);
        Assert.All(records, r =>
        {
            Assert.Equal(LoginPlatforms.WebApp, r.Platform);
            Assert.Equal(AuthenticationMethods.ExternalCredentials, r.AuthenticationMethod);
            Assert.Equal(LoginResults.Success, r.Result);
        });
        Assert.Contains(records, r => r.UserAgent == "Test-Agent/1.0");
        Assert.Contains(records, r => r.UserAgent == LoginUserAgents.MissingHeader);
    }

    [Fact]
    public async Task Scheduled_events_job_records_wrong_password_attempt_within_two_runs()
    {
        var dbConnection = fixtures.NewDatabase();
        await using var app = await StartBackendAsync(
            dbConnection,
            settings: new Dictionary<string, string?>
            {
                ["Auth:KeycloakEventsInterval"] = "00:00:05"
            },
            configureServices: services => services.AddHostedService<KeycloakEventsBootstrap>());

        Guid tenantAdminId;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var identityDb = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
            tenantAdminId = (await identityDb.Users.SingleAsync(u => u.Email == "tenant.admin@example.com")).Id;
        }

        var attempt = await Keycloak.SignInAsync(
            "tenant.admin@example.com",
            "WrongPassword99!",
            otpSecret: null,
            clientId: KeycloakFixture.WebAppClient);
        Assert.Null(attempt.AccessToken);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        AccessQr.Audit.Domain.LoginRecord? recorded = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using var scope = app.Services.CreateAsyncScope();
            recorded = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().LoginRecords
                .AsNoTracking()
                .FirstOrDefaultAsync(r =>
                    r.Email == "tenant.admin@example.com" && r.Result == LoginResults.InvalidCredentials);
            if (recorded is not null)
                break;
            await Task.Delay(500);
        }

        Assert.NotNull(recorded);
        Assert.Equal(tenantAdminId, recorded.UserId);
        Assert.Empty(recorded.GetRoles());
        Assert.Equal(LoginPlatforms.WebApp, recorded.Platform);
        Assert.Equal(AuthenticationMethods.ExternalCredentials, recorded.AuthenticationMethod);
        Assert.False(string.IsNullOrWhiteSpace(recorded.IpAddress));
        Assert.Equal(LoginUserAgents.KeycloakEvent, recorded.UserAgent);
        Assert.False(string.IsNullOrWhiteSpace(recorded.KeycloakEventId));
    }

    [Fact]
    public async Task Seven_consecutive_failures_lock_the_account_and_are_audited_once()
    {
        const string email = "ext.host@example.com";
        using var admin = await Keycloak.CreateAdminClientAsync();
        var userId = await FindKeycloakUserIdAsync(admin, email);
        var statePath = $"accessqr/attack-detection/brute-force/users/{userId}";
        using var cleared = await admin.DeleteAsync(statePath);
        cleared.EnsureSuccessStatusCode();
        var realm = await admin.GetFromJsonAsync<JsonElement>("accessqr");
        await SetLockoutTestRealmAsync(admin, realm, otpCodeReusable: true);
        try
        {
            await using var app = await StartBackendAsync(fixtures.NewDatabase());
            var startedAt = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var initial = await Keycloak.SignInAsync(email, Keycloak.ExtHostPassword, Keycloak.ExtHostOtpSecret,
                clientId: KeycloakFixture.WebAppClient);
            Assert.NotNull(initial.AccessToken);

            for (var attempt = 1; attempt <= 7; attempt++)
            {
                var failed = await Keycloak.SignInAsync(email, "WrongPassword99!", otpSecret: null,
                    clientId: KeycloakFixture.WebAppClient);
                Assert.Null(failed.AccessToken);
                if (attempt == 6)
                    await InvokeSyncAsync(app);
            }

            var state = await admin.GetFromJsonAsync<JsonElement>(statePath);
            Assert.True(state.GetProperty("disabled").GetBoolean());
            output.WriteLine("Keycloak: seven wrong passwords temporarily disabled the account.");
            var refused = await Keycloak.SignInAsync(email, Keycloak.ExtHostPassword, Keycloak.ExtHostOtpSecret,
                clientId: KeycloakFixture.WebAppClient);
            Assert.Null(refused.AccessToken);
            output.WriteLine("Keycloak: the correct password did not sign in while locked.");

            await InvokeSyncAsync(app);
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE [audit].[KeycloakEventCursors] SET [LastEventTimeMs] = 0;");
            await InvokeSyncAsync(app);

            var records = await db.LoginRecords.AsNoTracking()
                .Where(r => r.Email == email && r.OccurredAtUtc >= startedAt).ToListAsync();
            var locked = Assert.Single(records, r => r.Result == LoginResults.LockoutActivated);
            Assert.Equal(7, locked.FailedAttempts);
            Assert.NotNull(locked.UserId);
            Assert.Equal(LoginPlatforms.WebApp, locked.Platform);
            Assert.Equal(AuthenticationMethods.ExternalCredentials, locked.AuthenticationMethod);
            Assert.Equal(LoginUserAgents.KeycloakEvent, locked.UserAgent);
            Assert.Empty(locked.GetRoles());
            var seventhFailure = records.Single(r => r.Result == LoginResults.InvalidCredentials
                && r.OccurredAtUtc == locked.OccurredAtUtc);
            Assert.Equal(seventhFailure.IpAddress, locked.IpAddress);
            Assert.Contains(records, r => r.Result == LoginResults.AccountDisabled
                && r.OccurredAtUtc >= locked.OccurredAtUtc);
            output.WriteLine("SQL audit: one BLOQUEO_ACTIVADO (failed_attempts=7, browser=Desconocido) after replay, plus Cuenta deshabilitada.");
        }
        finally
        {
            await SetLockoutTestRealmAsync(admin, realm);
            using var reset = await admin.DeleteAsync(statePath);
            reset.EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task Successful_login_resets_failures_and_wrong_otp_counts_toward_expiring_lockout()
    {
        const string email = "ext.host@example.com";
        const string realmPath = "accessqr";
        using var admin = await Keycloak.CreateAdminClientAsync();
        var userId = await FindKeycloakUserIdAsync(admin, email);
        var statePath = $"accessqr/attack-detection/brute-force/users/{userId}";
        using var cleared = await admin.DeleteAsync(statePath);
        cleared.EnsureSuccessStatusCode();
        var realm = await admin.GetFromJsonAsync<JsonElement>(realmPath);
        await SetLockoutTestRealmAsync(admin, realm, lockoutSeconds: 10, otpCodeReusable: true);
        try
        {
            await using var app = await StartBackendAsync(fixtures.NewDatabase(),
                settings: new Dictionary<string, string?> { ["Auth:LockoutDuration"] = "00:00:10" });
            Assert.NotNull((await Keycloak.SignInAsync(email, Keycloak.ExtHostPassword, Keycloak.ExtHostOtpSecret,
                clientId: KeycloakFixture.WebAppClient)).AccessToken);
            for (var i = 0; i < 6; i++)
                Assert.Null((await Keycloak.SignInAsync(email, "WrongPassword99!", otpSecret: null,
                    clientId: KeycloakFixture.WebAppClient)).AccessToken);

            Assert.NotNull((await Keycloak.SignInAsync(email, Keycloak.ExtHostPassword, Keycloak.ExtHostOtpSecret,
                clientId: KeycloakFixture.WebAppClient)).AccessToken);

            for (var i = 0; i < 6; i++)
                Assert.Null((await Keycloak.SignInAsync(email, "WrongPassword99!", otpSecret: null,
                    clientId: KeycloakFixture.WebAppClient)).AccessToken);

            var state = await admin.GetFromJsonAsync<JsonElement>(statePath);
            Assert.False(state.GetProperty("disabled").GetBoolean());

            Assert.Null((await Keycloak.SignInWithWrongWebAppOtpAsync(email, Keycloak.ExtHostPassword)).AccessToken);
            state = await admin.GetFromJsonAsync<JsonElement>(statePath);
            Assert.True(state.GetProperty("disabled").GetBoolean());
            var events = await admin.GetFromJsonAsync<KeycloakAdminEvent[]>(
                $"accessqr/events?type=LOGIN_ERROR&client={KeycloakFixture.WebAppClient}&user={userId}&max=1");
            var otpFailure = Assert.Single(events!);
            Assert.Equal("invalid_user_credentials", otpFailure.Error);
            output.WriteLine("Keycloak: a wrong OTP is a credential failure.");
            await InvokeSyncAsync(app);

            await using var scope = app.Services.CreateAsyncScope();
            var audited = scope.ServiceProvider.GetRequiredService<AuditDbContext>().LoginRecords.AsNoTracking()
                .Where(record => record.Email == email);
            var records = audited
                .Where(record => record.OccurredAtUtc == DateTimeOffset.FromUnixTimeMilliseconds(otpFailure.Time)
                    || record.OccurredAtUtc == DateTimeOffset.FromUnixTimeMilliseconds(otpFailure.Time).AddSeconds(10));
            var locked = await records.SingleAsync(record => record.Result == LoginResults.LockoutActivated);
            Assert.Equal(email, locked.Email);
            Assert.Equal(7, locked.FailedAttempts);

            var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
            AccessQr.Audit.Domain.LoginRecord? unlocked;
            do
            {
                await Task.Delay(500);
                unlocked = await records.SingleOrDefaultAsync(record => record.Result == LoginResults.Unlocked);
            } while (unlocked is null && DateTimeOffset.UtcNow < deadline);
            Assert.NotNull(unlocked);
            Assert.Equal(LoginUnlockCauses.Expiry, unlocked.UnlockCause);
            Assert.Equal(locked.OccurredAtUtc.AddSeconds(10), unlocked.OccurredAtUtc);
            Assert.Null(unlocked.IpAddress);

            state = await admin.GetFromJsonAsync<JsonElement>(statePath);
            Assert.False(state.GetProperty("disabled").GetBoolean());
            Assert.Equal(7, state.GetProperty("numFailures").GetInt32());
            Assert.Null((await Keycloak.SignInAsync(email, "WrongPassword99!", otpSecret: null,
                clientId: KeycloakFixture.WebAppClient)).AccessToken);
            state = await admin.GetFromJsonAsync<JsonElement>(statePath);
            Assert.True(state.GetProperty("disabled").GetBoolean());
            Assert.Equal(8, state.GetProperty("numFailures").GetInt32());
            await InvokeSyncAsync(app);
            var relocked = await audited.SingleAsync(record => record.Result == LoginResults.LockoutActivated
                && record.OccurredAtUtc > locked.OccurredAtUtc);
            deadline = DateTimeOffset.UtcNow.AddSeconds(30);
            do
            {
                await Task.Delay(500);
                unlocked = await audited.SingleOrDefaultAsync(record => record.Result == LoginResults.Unlocked
                    && record.OccurredAtUtc == relocked.OccurredAtUtc.AddSeconds(10));
            } while (unlocked is null && DateTimeOffset.UtcNow < deadline);
            Assert.NotNull(unlocked);
            Assert.Equal(LoginUnlockCauses.Expiry, unlocked.UnlockCause);

            Assert.NotNull((await Keycloak.SignInAsync(email, Keycloak.ExtHostPassword, Keycloak.ExtHostOtpSecret,
                clientId: KeycloakFixture.WebAppClient)).AccessToken);
            output.WriteLine("Keycloak: 6 wrong passwords, a successful login, 6 more wrong passwords, wrong OTP => locked; correct login succeeds after expiry.");
            output.WriteLine("SQL audit: durable Wolverine expiry wrote one DESBLOQUEO (EXPIRY) at lock time + 10 seconds.");
        }
        finally
        {
            await SetLockoutTestRealmAsync(admin, realm);
            using var reset = await admin.DeleteAsync(statePath);
            reset.EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task Password_poll_cannot_advance_cursor_past_a_login_failure_arriving_between_polls()
    {
        const string client = KeycloakFixture.WebAppClient;
        const string loginEventId = "login-between-polls";
        const string passwordEventId = "password-between-polls";
        const string subject = "poll-order-user";
        var passwordTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var loginTime = passwordTime - 2 * SyncKeycloakLoginEventsHandler.LookbackWindowMs;
        var events = new List<KeycloakAdminEvent>();
        var eventClient = new RecordedEventsClient(events, () =>
        {
            if (events.Count != 0)
                return;

            events.Add(new(loginEventId, loginTime, "LOGIN_ERROR", client, subject, "198.51.100.1",
                "invalid_user_credentials", new Dictionary<string, string> { ["username"] = "poll-order@example.com" }));
            events.Add(new(passwordEventId, passwordTime, "UPDATE_PASSWORD_ERROR", client, subject, "198.51.100.1",
                "password_rejected", null));
        });
        await using var app = await StartBackendAsync(fixtures.NewDatabase(), configureServices: services =>
            services.AddSingleton<IKeycloakEventsClient>(eventClient));

        await InvokeSyncAsync(app);
        await InvokeSyncAsync(app);

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        Assert.Equal(passwordTime, (await db.KeycloakEventCursors.SingleAsync(cursor => cursor.ClientId == client)).LastEventTimeMs);
        Assert.Equal(1, await db.Set<AuditRecord>().CountAsync(record =>
            record.EntityId == subject && record.CorrelationId == $"keycloak-password:{passwordEventId}"));
        Assert.Equal(1, await db.LoginRecords.CountAsync(record => record.KeycloakEventId == loginEventId));
    }

    [Fact]
    public async Task Failure_reset_window_is_the_gap_between_attempts_across_sync_runs()
    {
        const string email = "ext.host@example.com";
        const string client = KeycloakFixture.WebAppClient;
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        var failures = new List<KeycloakAdminEvent>();
        const string continuousUser = "continuous-user";
        const string interruptedUser = "interrupted-user";
        for (var i = 0; i < 6; i++)
        {
            failures.Add(Failure(continuousUser, i, now.AddHours(-3 * (6 - i))));
            failures.Add(Failure(interruptedUser, i, now.AddHours(-13 - (5 - i))));
        }

        await using var app = await StartBackendAsync(fixtures.NewDatabase(), configureServices: services =>
            services.AddSingleton<IKeycloakEventsClient>(new RecordedEventsClient(failures)));
        await InvokeSyncAsync(app);
        failures.Add(Failure(continuousUser, 6, now));
        failures.Add(Failure(interruptedUser, 6, now));
        await InvokeSyncAsync(app);

        await using var scope = app.Services.CreateAsyncScope();
        var locks = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().LoginRecords.AsNoTracking()
            .Where(record => record.Result == LoginResults.LockoutActivated).ToListAsync();
        var locked = Assert.Single(locks);
        Assert.Equal(7, locked.FailedAttempts);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(now.ToUnixTimeMilliseconds()), locked.OccurredAtUtc);
        Assert.Equal("198.51.100.1", locked.IpAddress);

        static KeycloakAdminEvent Failure(string user, int attempt, DateTimeOffset time) => new(
            $"{user}:{attempt}", time.ToUnixTimeMilliseconds(), "LOGIN_ERROR", client, user,
            user == continuousUser ? "198.51.100.1" : "198.51.100.2",
            "invalid_user_credentials", new Dictionary<string, string> { ["username"] = email });
    }

    [Fact]
    public async Task A_backoffice_login_resets_the_webapp_failure_count()
    {
        const string email = "ext.host@example.com";
        using var admin = await Keycloak.CreateAdminClientAsync();
        var userId = await FindKeycloakUserIdAsync(admin, email);
        var statePath = $"accessqr/attack-detection/brute-force/users/{userId}";
        using var cleared = await admin.DeleteAsync(statePath);
        cleared.EnsureSuccessStatusCode();
        var realm = await admin.GetFromJsonAsync<JsonElement>("accessqr");
        await SetLockoutTestRealmAsync(admin, realm, otpCodeReusable: true);
        try
        {
            await using var app = await StartBackendAsync(fixtures.NewDatabase());
            var startedAt = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Assert.NotNull((await Keycloak.SignInAsync(email, Keycloak.ExtHostPassword, Keycloak.ExtHostOtpSecret,
                clientId: KeycloakFixture.BackofficeClient)).AccessToken);
            for (var attempt = 0; attempt < 4; attempt++)
                await FailWebAppSignIn();
            await InvokeSyncAsync(app);

            Assert.NotNull((await Keycloak.SignInAsync(email, Keycloak.ExtHostPassword, Keycloak.ExtHostOtpSecret,
                clientId: KeycloakFixture.BackofficeClient)).AccessToken);
            for (var attempt = 0; attempt < 4; attempt++)
                await FailWebAppSignIn();

            var state = await admin.GetFromJsonAsync<JsonElement>(statePath);
            Assert.False(state.GetProperty("disabled").GetBoolean());
            Assert.Equal(4, state.GetProperty("numFailures").GetInt32());
            await InvokeSyncAsync(app);

            await using var scope = app.Services.CreateAsyncScope();
            var locks = scope.ServiceProvider.GetRequiredService<AuditDbContext>().LoginRecords.AsNoTracking()
                .Where(record => record.Email == email && record.OccurredAtUtc >= startedAt
                    && record.Result == LoginResults.LockoutActivated);
            Assert.False(await locks.AnyAsync());
            for (var attempt = 0; attempt < 3; attempt++)
                await FailWebAppSignIn();
            state = await admin.GetFromJsonAsync<JsonElement>(statePath);
            Assert.True(state.GetProperty("disabled").GetBoolean());
            await InvokeSyncAsync(app);
            Assert.Equal(7, (await locks.SingleAsync()).FailedAttempts);
        }
        finally
        {
            await SetLockoutTestRealmAsync(admin, realm);
            using var reset = await admin.DeleteAsync(statePath);
            reset.EnsureSuccessStatusCode();
        }

        async Task FailWebAppSignIn() =>
            Assert.Null((await Keycloak.SignInAsync(email, "WrongPassword99!", otpSecret: null,
                clientId: KeycloakFixture.WebAppClient)).AccessToken);
    }

    [Fact(Skip = "Keycloak's broker checks realm brute-force state for linked Microsoft users, so SSO is also blocked while locked.")]
    public async Task Wrong_local_passwords_do_not_prevent_Dollarcity_sso()
    {
        const string email = "dual.role@dollarcity.com";
        Assert.NotNull((await Keycloak.SignInEmployeeAsync(email, clientId: KeycloakFixture.WebAppClient)).AccessToken);
        using var admin = await Keycloak.CreateAdminClientAsync();
        var userId = await FindKeycloakUserIdAsync(admin, email);
        try
        {
            for (var attempt = 0; attempt < 7; attempt++)
                Assert.Null((await Keycloak.SignInAsync(email, "WrongPassword99!", otpSecret: null,
                    clientId: KeycloakFixture.WebAppClient)).AccessToken);

            Assert.NotNull((await Keycloak.SignInEmployeeAsync(email,
                clientId: KeycloakFixture.WebAppClient)).AccessToken);
        }
        finally
        {
            using var reset = await admin.DeleteAsync($"accessqr/attack-detection/brute-force/users/{userId}");
            reset.EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task Scheduled_expiry_does_not_duplicate_a_password_reset_unlock()
    {
        await using var app = await StartBackendAsync(fixtures.NewDatabase());
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var writer = scope.ServiceProvider.GetRequiredService<ILoginRecordWriter>();
        var user = await scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>().Users
            .SingleAsync(u => u.Email == "tenant.admin@example.com");
        var at = DateTimeOffset.UtcNow.AddMinutes(-30);
        var entry = new LoginRecordEntry(null, KeycloakFixture.WebAppClient, user.Id, user.Email, [],
            LoginPlatforms.WebApp, AuthenticationMethods.ExternalCredentials, string.Empty, at, "127.0.0.1",
            LoginResults.LockoutActivated, LoginUserAgents.KeycloakEvent, FailedAttempts: 7);
        await writer.RecordAsync(entry);
        await writer.RecordAsync(entry with
        {
            Result = LoginResults.Unlocked,
            OccurredAtUtc = at.AddMinutes(1),
            FailedAttempts = null,
            UnlockCause = LoginUnlockCauses.PasswordReset
        });
        var id = await db.LoginRecords.Where(record => record.Result == LoginResults.LockoutActivated)
            .Select(record => record.Id).SingleAsync();
        await scope.ServiceProvider.GetRequiredService<IMessageBus>()
            .InvokeAsync(new RecordExpiredLoginLockout(id, at.AddMinutes(30)));
        var unlocked = await db.LoginRecords.SingleAsync(record => record.Result == LoginResults.Unlocked);
        Assert.Equal(LoginUnlockCauses.PasswordReset, unlocked.UnlockCause);
    }

    [Fact]
    public async Task Wrong_WebApp_otp_records_a_single_external_credentials_failure()
    {
        const string email = "ext.host@example.com";
        await using var app = await StartBackendAsync(fixtures.NewDatabase());
        using var admin = await Keycloak.CreateAdminClientAsync();
        var userId = await FindKeycloakUserIdAsync(admin, email);
        var eventsPath = $"accessqr/events?type=LOGIN_ERROR&client={KeycloakFixture.WebAppClient}&user={userId}";
        var before = await admin.GetFromJsonAsync<JsonElement[]>(eventsPath);
        await using var scope = app.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var user = await identity.Users.SingleAsync(user => user.Email == email);
        Assert.Null(user.KeycloakId);

        var attempt = await Keycloak.SignInWithWrongWebAppOtpAsync(email, Keycloak.ExtHostPassword);
        Assert.Null(attempt.AccessToken);
        Assert.Contains("name=\"otp\"", attempt.Page, StringComparison.Ordinal);

        var after = await admin.GetFromJsonAsync<JsonElement[]>(eventsPath);
        var @event = Assert.Single(after!, entry => !before!.Any(existing =>
            existing.GetProperty("id").GetString() == entry.GetProperty("id").GetString()));
        Assert.Equal("invalid_user_credentials", @event.GetProperty("error").GetString());
        Assert.False(@event.GetProperty("details").TryGetProperty("username", out _));
        var id = @event.GetProperty("id").GetString();
        await InvokeSyncAsync(app);
        await InvokeSyncAsync(app);
        var record = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().LoginRecords
            .AsNoTracking().SingleAsync(entry => entry.KeycloakEventId == id);
        Assert.Equal(LoginResults.InvalidCredentials, record.Result);
        Assert.Equal(AuthenticationMethods.ExternalCredentials, record.AuthenticationMethod);
        Assert.Equal(email, record.Email);
        Assert.Equal(user.Id, record.UserId);
    }

    [Fact]
    public async Task Events_job_records_unknown_email_empty_email_disabled_account_and_is_idempotent()
    {
        var dbConnection = fixtures.NewDatabase();
        await using var app = await StartBackendAsync(dbConnection);

        var unknownEmail = $"nadie.{Guid.NewGuid():N}@example.com";
        var unknownAttempt = await Keycloak.SignInAsync(unknownEmail, "WrongPassword99!", otpSecret: null,
            clientId: KeycloakFixture.WebAppClient);
        Assert.Null(unknownAttempt.AccessToken);
        var emptyAttempt = await Keycloak.SignInAsync(string.Empty, "SomePassword99!", otpSecret: null,
            clientId: KeycloakFixture.WebAppClient);
        Assert.Null(emptyAttempt.AccessToken);

        using var admin = await Keycloak.CreateAdminClientAsync();
        var extHostId = await FindKeycloakUserIdAsync(admin, "ext.host@example.com");
        await SetKeycloakUserEnabledAsync(admin, extHostId, enabled: false);
        try
        {
            var disabledAttempt = await Keycloak.SignInAsync("ext.host@example.com", Keycloak.ExtHostPassword,
                otpSecret: null, clientId: KeycloakFixture.WebAppClient);
            Assert.Null(disabledAttempt.AccessToken);
        }
        finally
        {
            await SetKeycloakUserEnabledAsync(admin, extHostId, enabled: true);
        }

        await InvokeSyncAsync(app);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var records = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().LoginRecords
                .AsNoTracking().ToListAsync();

            var unknownRecord = Assert.Single(records, r => r.Email == unknownEmail);
            Assert.Equal(LoginResults.InvalidCredentials, unknownRecord.Result);
            Assert.Null(unknownRecord.UserId);
            Assert.Equal(LoginPlatforms.WebApp, unknownRecord.Platform);
            Assert.Equal(AuthenticationMethods.ExternalCredentials, unknownRecord.AuthenticationMethod);
            Assert.Equal(LoginUserAgents.KeycloakEvent, unknownRecord.UserAgent);

            var emptyRecord = records.FirstOrDefault(r => r.Result == LoginResults.FailedEmptyField);
            Assert.NotNull(emptyRecord);
            Assert.Equal(string.Empty, emptyRecord.Email);
            Assert.Equal(LoginUserAgents.KeycloakEvent, emptyRecord.UserAgent);

            var disabledRecord = records.FirstOrDefault(r =>
                r.Email == "ext.host@example.com" && r.Result == LoginResults.AccountDisabled);
            Assert.NotNull(disabledRecord);
            Assert.Equal(LoginUserAgents.KeycloakEvent, disabledRecord.UserAgent);

            // Reset cursor to 0 and re-run sync to verify idempotency by KeycloakEventId.
            var countBefore = records.Count;
            var auditDb = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
            await auditDb.Database.ExecuteSqlRawAsync(
                "UPDATE [audit].[KeycloakEventCursors] SET [LastEventTimeMs] = 0;");

            await InvokeSyncAsync(app);

            var countAfter = await auditDb.LoginRecords.AsNoTracking().CountAsync();
            Assert.Equal(countBefore, countAfter);

            for (var attempt = 1; attempt < 10; attempt++)
                Assert.Null((await Keycloak.SignInAsync(unknownEmail, "WrongPassword99!", otpSecret: null,
                    clientId: KeycloakFixture.WebAppClient)).AccessToken);

            await InvokeSyncAsync(app);
            Assert.False(await auditDb.LoginRecords.AnyAsync(r =>
                r.Email == unknownEmail && r.Result == LoginResults.LockoutActivated));
        }
    }

    [Fact]
    public async Task Events_job_logs_error_when_table_unavailable_and_writes_record_once_table_recovers()
    {
        var dbConnection = fixtures.NewDatabase();
        var logSink = new ErrorLogCapture();
        await using var app = await StartBackendAsync(dbConnection,
            configureLogging: logging => logging.AddProvider(logSink));

        // First sync any pre-existing events so cursor is up to date.
        await InvokeSyncAsync(app);

        var probeEmail = $"outage.{Guid.NewGuid():N}@example.com";
        await using (var conn = new SqlConnection(dbConnection))
        {
            await conn.OpenAsync();
            await ExecuteAsync(conn, "EXEC sp_rename N'audit.LoginRecords', N'LoginRecords_Unavailable';");
        }

        try
        {
            var attempt = await Keycloak.SignInAsync(probeEmail, "WrongPassword99!", otpSecret: null,
                clientId: KeycloakFixture.WebAppClient);
            Assert.Null(attempt.AccessToken);

            await InvokeSyncAsync(app);
            Assert.Contains(logSink.Errors, entry => entry.Contains("Failed to sync Keycloak login events", StringComparison.Ordinal));
        }
        finally
        {
            await using var conn = new SqlConnection(dbConnection);
            await conn.OpenAsync();
            await ExecuteAsync(conn, "EXEC sp_rename N'audit.LoginRecords_Unavailable', N'LoginRecords';");
        }

        await InvokeSyncAsync(app);

        await using var scope = app.Services.CreateAsyncScope();
        var recovered = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().LoginRecords
            .AsNoTracking()
            .SingleOrDefaultAsync(r => r.Email == probeEmail);
        Assert.NotNull(recovered);
        Assert.Equal(LoginResults.InvalidCredentials, recovered.Result);
    }

    [Fact]
    public async Task Unknown_email_and_known_email_wrong_password_have_similar_median_response_times()
    {
        var knownEmail = $"timing-known-{Guid.NewGuid():N}@example.com";
        var password = KeycloakFixture.NewPassword();
        using (var admin = await Keycloak.CreateAdminClientAsync())
        {
            using var create = await admin.PostAsJsonAsync("accessqr/users", new
            {
                username = knownEmail,
                email = knownEmail,
                firstName = "Timing",
                lastName = "Probe",
                enabled = true,
                emailVerified = true,
                credentials = new[] { new { type = "password", value = password, temporary = false } }
            });
            create.EnsureSuccessStatusCode();
        }

        var unknownTimes = new List<double>(20);
        var knownTimes = new List<double>(20);

        for (var i = 0; i < 20; i++)
        {
            var swUnknown = Stopwatch.StartNew();
            await Keycloak.SignInAsync($"timing.unknown.{i}@example.com", "WrongPassword99!", otpSecret: null,
                clientId: KeycloakFixture.WebAppClient);
            swUnknown.Stop();
            unknownTimes.Add(swUnknown.Elapsed.TotalMilliseconds);

            var swKnown = Stopwatch.StartNew();
            await Keycloak.SignInAsync(knownEmail, "WrongPassword99!", otpSecret: null,
                clientId: KeycloakFixture.WebAppClient);
            swKnown.Stop();
            knownTimes.Add(swKnown.Elapsed.TotalMilliseconds);
        }

        var diff = Math.Abs(Median(unknownTimes) - Median(knownTimes));
        Assert.True(diff < 200, $"Expected median response time difference < 200 ms, got {diff:F1} ms.");
    }

    [Fact]
    public void Realm_json_configures_accessqr_backend_with_minimal_service_account_and_placeholder_secret()
    {
        var realmPath = Path.Combine(BackendFixtures.RepositoryRoot(), "keycloak", "realms", "accessqr-realm.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(realmPath));
        var root = doc.RootElement;

        Assert.True(root.GetProperty("bruteForceProtected").GetBoolean());
        Assert.False(root.GetProperty("permanentLockout").GetBoolean());
        Assert.Equal(7, root.GetProperty("failureFactor").GetInt32());
        Assert.Equal(1800, root.GetProperty("waitIncrementSeconds").GetInt32());
        Assert.Equal(1800, root.GetProperty("maxFailureWaitSeconds").GetInt32());
        Assert.Equal(43200, root.GetProperty("maxDeltaTimeSeconds").GetInt32());

        var backendClient = root.GetProperty("clients").EnumerateArray()
            .Single(c => c.GetProperty("clientId").GetString() == "accessqr-backend");
        Assert.False(backendClient.GetProperty("publicClient").GetBoolean());
        Assert.True(backendClient.GetProperty("serviceAccountsEnabled").GetBoolean());
        Assert.False(backendClient.GetProperty("standardFlowEnabled").GetBoolean());
        Assert.False(backendClient.GetProperty("implicitFlowEnabled").GetBoolean());
        Assert.False(backendClient.GetProperty("directAccessGrantsEnabled").GetBoolean());
        var secret = backendClient.GetProperty("secret").GetString();
        Assert.NotNull(secret);
        Assert.StartsWith("${", secret, StringComparison.Ordinal);
        Assert.EndsWith("}", secret, StringComparison.Ordinal);

        var serviceAccount = root.GetProperty("users").EnumerateArray()
            .Single(u => u.TryGetProperty("serviceAccountClientId", out var id)
                && id.GetString() == "accessqr-backend");
        var clientRoles = serviceAccount.GetProperty("clientRoles");
        var roleClients = clientRoles.EnumerateObject().Select(p => p.Name).ToArray();
        Assert.Equal(["realm-management"], roleClients);
        var roles = clientRoles.GetProperty("realm-management").EnumerateArray()
            .Select(r => r.GetString()!).ToArray();
        Assert.Contains("view-events", roles);
        Assert.Contains("view-users", roles);
        var allowedRoles = new HashSet<string>(["view-events", "manage-users", "view-users"], StringComparer.Ordinal);
        Assert.All(roles, role => Assert.Contains(role, allowedRoles));
    }

    private Task<WebApplication> StartBackendAsync(
        string connectionString,
        IReadOnlyDictionary<string, string?>? settings = null,
        Action<IServiceCollection>? configureServices = null,
        Action<ILoggingBuilder>? configureLogging = null)
    {
        var merged = new Dictionary<string, string?>
        {
            ["Auth:Authority"] = Keycloak.Authority,
            ["Keycloak:BackendClientSecret"] = Keycloak.BackendClientSecret
        };
        if (settings is not null)
        {
            foreach (var (key, value) in settings)
                merged[key] = value;
        }
        return BackendHost.StartAsync(connectionString, settings: merged,
            configureServices: configureServices, configureLogging: configureLogging);
    }

    private static async Task InvokeSyncAsync(WebApplication app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        await bus.InvokeAsync(new SyncKeycloakLoginEvents(ScheduleNext: false));
    }

    private sealed class RecordedEventsClient(List<KeycloakAdminEvent> events, Action? onPasswordPoll = null) : IKeycloakEventsClient
    {
        public Task<IReadOnlyList<KeycloakAdminEvent>> GetEventsAsync(string? clientId,
            IReadOnlyCollection<string> eventTypes, long sinceTimeMs, CancellationToken cancellationToken = default)
        {
            if (eventTypes.Contains("UPDATE_PASSWORD"))
                onPasswordPoll?.Invoke();

            return Task.FromResult<IReadOnlyList<KeycloakAdminEvent>>(events.Where(ev => (clientId is null || ev.ClientId == clientId)
                && ev.Time >= sinceTimeMs && eventTypes.Contains(ev.Type)).OrderBy(ev => ev.Time).ToArray());
        }

        public Task<KeycloakEventUser?> GetUserAsync(string userId, CancellationToken cancellationToken = default) =>
            Task.FromResult<KeycloakEventUser?>(null);
    }

    private static async Task SetLockoutTestRealmAsync(HttpClient admin, JsonElement realm,
        int? lockoutSeconds = null, bool? otpCodeReusable = null)
    {
        var reusable = otpCodeReusable ?? realm.GetProperty("otpPolicyCodeReusable").GetBoolean();
        using var response = await admin.PutAsJsonAsync("accessqr", new
        {
            waitIncrementSeconds = lockoutSeconds ?? realm.GetProperty("waitIncrementSeconds").GetInt32(),
            maxFailureWaitSeconds = lockoutSeconds ?? realm.GetProperty("maxFailureWaitSeconds").GetInt32(),
            otpPolicyType = realm.GetProperty("otpPolicyType").GetString(),
            otpPolicyAlgorithm = realm.GetProperty("otpPolicyAlgorithm").GetString(),
            otpPolicyDigits = realm.GetProperty("otpPolicyDigits").GetInt32(),
            otpPolicyPeriod = realm.GetProperty("otpPolicyPeriod").GetInt32(),
            otpPolicyLookAheadWindow = realm.GetProperty("otpPolicyLookAheadWindow").GetInt32(),
            otpPolicyInitialCounter = realm.GetProperty("otpPolicyInitialCounter").GetInt32(),
            otpPolicyCodeReusable = reusable
        });
        response.EnsureSuccessStatusCode();
        var updated = await admin.GetFromJsonAsync<JsonElement>("accessqr");
        Assert.Equal(reusable, updated.GetProperty("otpPolicyCodeReusable").GetBoolean());
    }

    private static async Task<string> FindKeycloakUserIdAsync(HttpClient admin, string email)
    {
        var users = await admin.GetFromJsonAsync<JsonElement>(
            $"accessqr/users?username={Uri.EscapeDataString(email)}&exact=true");
        return users[0].GetProperty("id").GetString()!;
    }

    private static async Task SetKeycloakUserEnabledAsync(HttpClient admin, string userId, bool enabled)
    {
        using var content = new StringContent(
            JsonSerializer.Serialize(new { enabled }), Encoding.UTF8, "application/json");
        using var response = await admin.PutAsync($"accessqr/users/{userId}", content);
        response.EnsureSuccessStatusCode();
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 0 ? (values[mid - 1] + values[mid]) / 2.0 : values[mid];
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class ErrorLogCapture : ILoggerProvider
    {
        public ConcurrentQueue<string> Errors { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(Errors);
        public void Dispose() { }

        private sealed class CaptureLogger(ConcurrentQueue<string> errors) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Error)
                    errors.Enqueue(formatter(state, exception));
            }
        }
    }
}
