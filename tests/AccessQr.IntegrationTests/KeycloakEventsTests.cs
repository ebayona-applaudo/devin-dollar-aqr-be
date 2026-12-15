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

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class KeycloakEventsTests(BackendFixtures fixtures)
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
        Assert.Null(await identity.Users.Where(user => user.Email == email)
            .Select(user => user.KeycloakId).SingleAsync());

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
