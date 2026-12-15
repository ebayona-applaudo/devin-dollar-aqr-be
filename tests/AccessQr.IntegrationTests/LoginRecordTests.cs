using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessQr.Audit.Commands;
using AccessQr.Audit.Domain;
using AccessQr.Audit.Persistence;
using AccessQr.IdentityAccess.Domain;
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
public sealed class LoginRecordTests(BackendFixtures fixtures, ITestOutputHelper output)
{
    private KeycloakFixture Keycloak => fixtures.Keycloak;

    [Fact]
    public async Task Backoffice_sign_in_records_once_with_expected_fields_and_ignores_client_platform_body()
    {
        var token = (await Keycloak.SignInEmployeeAsync("sysadmin@dollarcity.com")).Token;
        await using var app = await StartBackendAsync(fixtures.NewDatabase(), useTestServer: false,
            settings: new Dictionary<string, string?> { ["ForwardedHeaders:KnownProxies:0"] = "127.0.0.1" });
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var response = await SendSessionAsync(client, token,
            bodyJson: """{"platform":"Web App"}""",
            forwardedFor: "203.0.113.42");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var sessionUser = await response.Content.ReadFromJsonAsync<JsonElement>();
        var userId = sessionUser.GetProperty("id").GetGuid();

        await using var scope = app.Services.CreateAsyncScope();
        var record = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().LoginRecords
            .AsNoTracking().SingleAsync();
        Assert.Equal(7, record.Id.Version);
        Assert.Equal(userId, record.UserId);
        Assert.Equal("sysadmin@dollarcity.com", record.Email);
        Assert.Equal(LoginPlatforms.BackOffice, record.Platform);
        Assert.Equal(AuthenticationMethods.SsoAd, record.AuthenticationMethod);
        Assert.Equal(["Administrador del Sistema"], record.GetRoles());
        Assert.Equal(string.Empty, record.Company);
        Assert.Equal(LoginResults.Success, record.Result);
        Assert.Equal(TimeSpan.Zero, record.OccurredAtUtc.Offset);
        Assert.Equal("203.0.113.42", record.IpAddress);
        Assert.Equal(KeycloakFixture.BackofficeClient, record.ClientId);
        Assert.False(string.IsNullOrWhiteSpace(record.SessionId));
    }

    [Fact]
    public async Task Repeated_and_concurrent_session_calls_for_the_same_token_write_exactly_one_record()
    {
        var token = (await Keycloak.SignInEmployeeAsync("sysadmin@dollarcity.com")).Token;
        await using var app = await StartBackendAsync(fixtures.NewDatabase());
        using var client = app.GetTestClient();

        var first = await SendSessionAsync(client, token);
        var parallel = await Task.WhenAll(SendSessionAsync(client, token), SendSessionAsync(client, token));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.All(parallel, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));

        await using var scope = app.Services.CreateAsyncScope();
        var count = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().LoginRecords.CountAsync();
        Assert.Equal(1, count);
    }

    [Theory]
    [InlineData("no.role@dollarcity.com", false)]
    [InlineData("inactive.user@dollarcity.com", false)]
    [InlineData("building.admin@dollarcity.com", false)]
    [InlineData("bo.limited@dollarcity.com", true)]
    public async Task Backoffice_sign_in_without_effective_permissions_is_recorded_as_denied(string email, bool archive)
    {
        var token = (await Keycloak.SignInEmployeeAsync(email)).Token;
        await using var app = await StartBackendAsync(fixtures.NewDatabase(), useTestServer: false);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        await using var scope = app.Services.CreateAsyncScope();
        if (archive)
        {
            var identity = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
            await identity.Users.Where(user => user.Email == email)
                .ExecuteUpdateAsync(update => update.SetProperty(user => user.Status, UserStatus.Archived));
        }

        using var session = await SendSessionAsync(client, token);
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        var sessionUser = await session.Content.ReadFromJsonAsync<JsonElement>();
        var userId = sessionUser.GetProperty("id").GetGuid();
        using var permissionsRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/me/permissions");
        permissionsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var permissions = await client.SendAsync(permissionsRequest);
        Assert.Equal(HttpStatusCode.OK, permissions.StatusCode);
        var snapshot = await permissions.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Empty(snapshot.GetProperty("permissions").EnumerateArray());
        Assert.Equal(userId, snapshot.GetProperty("userId").GetGuid());

        using var retry = await SendSessionAsync(client, token);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        var record = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().LoginRecords
            .AsNoTracking().SingleAsync(entry => entry.UserId == userId);
        Assert.Equal(LoginPlatforms.BackOffice, record.Platform);
        Assert.Equal("Sin permisos", record.Result);
        output.WriteLine($"{email}: POST /api/v1/auth/session {(int)session.StatusCode}, " +
            $"GET /api/v1/me/permissions {(int)permissions.StatusCode} permissions=[], login result: {record.Result}");
    }

    [Fact]
    public async Task External_tenant_admin_WebApp_sign_in_records_WebApp_EXTERNAL_CREDENTIALS_and_no_backoffice_roles()
    {
        var token = (await Keycloak.SignInAsync(
            "tenant.admin@example.com",
            Keycloak.TenantAdminPassword,
            Keycloak.TenantAdminOtpSecret,
            clientId: KeycloakFixture.WebAppClient)).Token;
        await using var app = await StartBackendAsync(fixtures.NewDatabase());
        using var client = app.GetTestClient();

        using var response = await SendSessionAsync(client, token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var scope = app.Services.CreateAsyncScope();
        var record = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().LoginRecords
            .AsNoTracking().SingleAsync();
        Assert.Equal("tenant.admin@example.com", record.Email);
        Assert.Equal(LoginPlatforms.WebApp, record.Platform);
        Assert.Equal(AuthenticationMethods.ExternalCredentials, record.AuthenticationMethod);
        Assert.Empty(record.GetRoles());
        Assert.Equal(string.Empty, record.Company);
        Assert.Equal(LoginResults.Success, record.Result);
    }

    [Fact]
    public async Task Dual_role_employee_WebApp_sign_in_records_no_backoffice_role_and_Dollarcity_company()
    {
        var token = (await Keycloak.SignInEmployeeAsync("dual.role@dollarcity.com", clientId: KeycloakFixture.WebAppClient)).Token;
        await using var app = await StartBackendAsync(fixtures.NewDatabase());
        using var client = app.GetTestClient();

        using var response = await SendSessionAsync(client, token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var scope = app.Services.CreateAsyncScope();
        var record = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().LoginRecords
            .AsNoTracking().SingleAsync();
        Assert.Equal("dual.role@dollarcity.com", record.Email);
        Assert.Equal(LoginPlatforms.WebApp, record.Platform);
        Assert.Equal(AuthenticationMethods.SsoAd, record.AuthenticationMethod);
        Assert.Empty(record.GetRoles());
        Assert.Equal("Dollarcity", record.Company);
        Assert.Equal(LoginResults.Success, record.Result);
    }

    [Fact]
    public async Task Renaming_a_role_does_not_change_roles_snapshot_on_existing_login_records()
    {
        var token = (await Keycloak.SignInEmployeeAsync("sysadmin@dollarcity.com")).Token;
        await using var app = await StartBackendAsync(fixtures.NewDatabase());
        using var client = app.GetTestClient();

        using var response = await SendSessionAsync(client, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var identityDb = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
            await identityDb.Database.ExecuteSqlRawAsync(
                "UPDATE [identity_access].[BackofficeRoles] SET [Name] = N'Super Administrador Renombrado' WHERE [Name] = N'Administrador del Sistema'");
        }

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var record = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().LoginRecords
                .AsNoTracking().SingleAsync();
            Assert.Equal(["Administrador del Sistema"], record.GetRoles());
        }
    }

    [Fact]
    public async Task Application_database_login_can_insert_and_select_but_cannot_update_or_delete_login_records()
    {
        var connectionString = fixtures.NewDatabase();
        await using var app = await StartBackendAsync(connectionString);

        var loginName = $"aqr_app_{Guid.NewGuid():N}"[..24];
        var password = $"Aq{RandomNumberGenerator.GetHexString(12, lowercase: true)}7!";
        var database = new SqlConnectionStringBuilder(connectionString).InitialCatalog;

        await using (var admin = new SqlConnection(connectionString))
        {
            await admin.OpenAsync();
            await ExecuteAsync(admin, $"""
                CREATE LOGIN [{loginName}] WITH PASSWORD = N'{password}', CHECK_POLICY = OFF;
                CREATE USER [{loginName}] FOR LOGIN [{loginName}];
                ALTER ROLE [{AuditDbContext.AppDatabaseRole}] ADD MEMBER [{loginName}];
                """);
        }

        try
        {
            var appConnectionString = new SqlConnectionStringBuilder(connectionString)
            {
                UserID = loginName,
                Password = password
            }.ConnectionString;

            var recordId = Guid.CreateVersion7();
            await using var appConnection = new SqlConnection(appConnectionString);
            await appConnection.OpenAsync();

            await ExecuteAsync(appConnection, $"""
                INSERT INTO [audit].[LoginRecords]
                    ([Id], [SessionId], [ClientId], [UserId], [Email], [RolesJson], [Platform],
                     [AuthenticationMethod], [Company], [OccurredAtUtc], [IpAddress], [Result])
                VALUES
                    ('{recordId}', N'sid-grant-test', N'accessqr-backoffice', '{Guid.CreateVersion7()}',
                     N'sysadmin@dollarcity.com', N'[]', N'BackOffice', N'SSO_AD', N'',
                     SYSUTCDATETIME(), N'unknown', N'Exitoso');
                """);

            await using (var select = new SqlCommand($"SELECT COUNT(*) FROM [audit].[LoginRecords] WHERE [Id] = '{recordId}'", appConnection))
                Assert.Equal(1, (int)(await select.ExecuteScalarAsync())!);

            var updateError = await Assert.ThrowsAsync<SqlException>(() =>
                ExecuteAsync(appConnection, $"UPDATE [audit].[LoginRecords] SET [Email] = N'tampered@example.com' WHERE [Id] = '{recordId}'"));
            Assert.Equal(229, updateError.Number);

            var deleteError = await Assert.ThrowsAsync<SqlException>(() =>
                ExecuteAsync(appConnection, $"DELETE FROM [audit].[LoginRecords] WHERE [Id] = '{recordId}'"));
            Assert.Equal(229, deleteError.Number);

            // Also verify EF Core interceptor rejects edits/deletes on LoginRecord.
            await using var scope = app.Services.CreateAsyncScope();
            var auditDb = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
            var tracked = await auditDb.LoginRecords.SingleAsync(r => r.Id == recordId);
            auditDb.Entry(tracked).Property(r => r.Email).CurrentValue = "tampered@example.com";
            await Assert.ThrowsAsync<InvalidOperationException>(() => auditDb.SaveChangesAsync());
            auditDb.ChangeTracker.Clear();
            auditDb.Remove(await auditDb.LoginRecords.SingleAsync(r => r.Id == recordId));
            await Assert.ThrowsAsync<InvalidOperationException>(() => auditDb.SaveChangesAsync());

            // Also verify HTTP mutation verbs on login-record routes are rejected.
            using var client = app.GetTestClient();
            foreach (var method in new[] { HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
            {
                using var resp = await client.SendAsync(new HttpRequestMessage(method, $"/api/v1/login-history/{recordId}"));
                Assert.Contains(resp.StatusCode, new[] { HttpStatusCode.MethodNotAllowed, HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
            }
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await using var master = new SqlConnection(new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString);
            await master.OpenAsync();
            await ExecuteAsync(master, $"""
                USE [{database}];
                IF DATABASE_PRINCIPAL_ID(N'{loginName}') IS NOT NULL DROP USER [{loginName}];
                USE [master];
                IF SUSER_ID(N'{loginName}') IS NOT NULL DROP LOGIN [{loginName}];
                """);
        }
    }

    [Fact]
    public async Task Request_without_IP_information_stores_unknown()
    {
        var token = (await Keycloak.SignInEmployeeAsync("bo.limited@dollarcity.com")).Token;
        await using var app = await StartBackendAsync(fixtures.NewDatabase());
        using var client = app.GetTestClient();

        using var response = await SendSessionAsync(client, token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var scope = app.Services.CreateAsyncScope();
        var record = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().LoginRecords
            .AsNoTracking().SingleAsync();
        Assert.Equal("unknown", record.IpAddress);
    }

    [Fact]
    public async Task Retention_job_removes_records_older_than_90_days_and_keeps_newer_ones_using_purge_role()
    {
        var connectionString = fixtures.NewDatabase();
        var purgeLogin = $"aqr_prg_{Guid.NewGuid():N}"[..24];
        var purgePassword = $"Aq{RandomNumberGenerator.GetHexString(12, lowercase: true)}7!";
        var database = new SqlConnectionStringBuilder(connectionString).InitialCatalog;

        await using var seedApp = await StartBackendAsync(connectionString);
        var nowUtc = DateTimeOffset.UtcNow;
        var expiredId = Guid.CreateVersion7();
        var retainedId = Guid.CreateVersion7();

        await using (var scope = seedApp.Services.CreateAsyncScope())
        {
            var auditDb = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
            auditDb.LoginRecords.Add(new LoginRecord(new LoginRecordEntry(
                "sid-expired", KeycloakFixture.BackofficeClient, Guid.CreateVersion7(), "old@dollarcity.com",
                [], LoginPlatforms.BackOffice, AuthenticationMethods.SsoAd, string.Empty,
                nowUtc.AddDays(-91), "192.0.2.1", LoginResults.Success)));
            auditDb.LoginRecords.Add(new LoginRecord(new LoginRecordEntry(
                "sid-retained", KeycloakFixture.BackofficeClient, Guid.CreateVersion7(), "recent@dollarcity.com",
                [], LoginPlatforms.BackOffice, AuthenticationMethods.SsoAd, string.Empty,
                nowUtc.AddDays(-89), "192.0.2.2", LoginResults.Success)));
            await auditDb.SaveChangesAsync();
            expiredId = (await auditDb.LoginRecords.AsNoTracking().SingleAsync(r => r.SessionId == "sid-expired")).Id;
            retainedId = (await auditDb.LoginRecords.AsNoTracking().SingleAsync(r => r.SessionId == "sid-retained")).Id;
        }
        await seedApp.DisposeAsync();

        await using (var admin = new SqlConnection(connectionString))
        {
            await admin.OpenAsync();
            await ExecuteAsync(admin, $"""
                CREATE LOGIN [{purgeLogin}] WITH PASSWORD = N'{purgePassword}', CHECK_POLICY = OFF;
                CREATE USER [{purgeLogin}] FOR LOGIN [{purgeLogin}];
                ALTER ROLE [{AuditDbContext.PurgeDatabaseRole}] ADD MEMBER [{purgeLogin}];
                """);
        }

        try
        {
            var purgeConnectionString = new SqlConnectionStringBuilder(connectionString)
            {
                UserID = purgeLogin,
                Password = purgePassword
            }.ConnectionString;

            await using var app = await StartBackendAsync(connectionString, settings: new Dictionary<string, string?>
            {
                ["ConnectionStrings:accessqr_audit_purge"] = purgeConnectionString
            });

            await using (var scope = app.Services.CreateAsyncScope())
            {
                var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
                await bus.InvokeAsync(new PurgeExpiredLoginRecords(ScheduleNext: true));
            }

            await using (var scope = app.Services.CreateAsyncScope())
            {
                var remaining = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().LoginRecords
                    .AsNoTracking().ToListAsync();
                var only = Assert.Single(remaining);
                Assert.Equal(retainedId, only.Id);
                Assert.NotEqual(expiredId, only.Id);
            }

            // Verify next daily UTC run was durably scheduled in Wolverine.
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(
                "SELECT COUNT(*) FROM [messaging].[wolverine_incoming_envelopes] WHERE [message_type] LIKE N'%PurgeExpiredLoginRecords%' AND [status] = N'Scheduled'",
                conn);
            Assert.Equal(1, (int)(await cmd.ExecuteScalarAsync())!);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await using var master = new SqlConnection(new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString);
            await master.OpenAsync();
            await ExecuteAsync(master, $"""
                USE [{database}];
                IF DATABASE_PRINCIPAL_ID(N'{purgeLogin}') IS NOT NULL DROP USER [{purgeLogin}];
                USE [master];
                IF SUSER_ID(N'{purgeLogin}') IS NOT NULL DROP LOGIN [{purgeLogin}];
                """);
        }
    }

    [Fact]
    public async Task Sign_in_still_succeeds_and_logs_an_error_when_login_record_table_is_unavailable()
    {
        var token = (await Keycloak.SignInEmployeeAsync("sysadmin@dollarcity.com")).Token;
        var connectionString = fixtures.NewDatabase();
        var logSink = new ErrorLogCapture();
        await using var app = await StartBackendAsync(connectionString, configureLogging: logging => logging.AddProvider(logSink));
        using var client = app.GetTestClient();

        await using (var conn = new SqlConnection(connectionString))
        {
            await conn.OpenAsync();
            await ExecuteAsync(conn, "EXEC sp_rename N'audit.LoginRecords', N'LoginRecords_Unavailable';");
        }

        using var response = await SendSessionAsync(client, token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var user = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("sysadmin@dollarcity.com", user.GetProperty("email").GetString());
        Assert.Contains(logSink.Errors, entry => entry.Contains("Failed to record sign-in", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Login_history_user_lookup_resolves_codes_names_and_missing_users()
    {
        var fakeCodes = new FakeWebAppUserCodeProvider();
        await using var app = await StartBackendAsync(fixtures.NewDatabase(),
            configureServices: services => services.AddSingleton<IWebAppUserCodeProvider>(fakeCodes));

        await using var scope = app.Services.CreateAsyncScope();
        var identityDb = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var dual = await identityDb.Users.SingleAsync(u => u.Email == "dual.role@dollarcity.com");
        var admin = await identityDb.Users.SingleAsync(u => u.Email == "building.admin@dollarcity.com");
        var missingUserId = Guid.CreateVersion7();

        fakeCodes.Add(dual.Id, "DC-001");
        fakeCodes.Add(admin.Id, "ADM-003");
        fakeCodes.Add(admin.Id, "ADM-001");

        var lookup = scope.ServiceProvider.GetRequiredService<ILoginHistoryUserLookup>();
        var resolved = await lookup.ResolveAsync(
        [
            new LoginHistoryUserQuery(dual.Id, LoginPlatforms.BackOffice, dual.Email),
            new LoginHistoryUserQuery(dual.Id, LoginPlatforms.WebApp, dual.Email),
            new LoginHistoryUserQuery(admin.Id, LoginPlatforms.WebApp, admin.Email),
            new LoginHistoryUserQuery(missingUserId, LoginPlatforms.BackOffice, "deleted@dollarcity.com")
        ]);

        Assert.Equal(dual.BusinessCode, resolved[(dual.Id, LoginPlatforms.BackOffice)].Code);
        Assert.Equal("Daniela Romero", resolved[(dual.Id, LoginPlatforms.BackOffice)].DisplayName);
        Assert.Equal("DC-001", resolved[(dual.Id, LoginPlatforms.WebApp)].Code);
        Assert.Equal("ADM-001", resolved[(admin.Id, LoginPlatforms.WebApp)].Code);
        Assert.Equal("Beatriz Hernández", resolved[(admin.Id, LoginPlatforms.WebApp)].DisplayName);

        var deleted = resolved[(missingUserId, LoginPlatforms.BackOffice)];
        Assert.Equal(string.Empty, deleted.Code);
        Assert.Equal(string.Empty, deleted.DisplayName);
        Assert.Equal("deleted@dollarcity.com", deleted.Email);
    }

    private Task<WebApplication> StartBackendAsync(
        string connectionString,
        bool useTestServer = true,
        IReadOnlyDictionary<string, string?>? settings = null,
        Action<IServiceCollection>? configureServices = null,
        Action<ILoggingBuilder>? configureLogging = null)
    {
        var merged = new Dictionary<string, string?> { ["Auth:Authority"] = Keycloak.Authority };
        if (settings is not null)
        {
            foreach (var (key, value) in settings)
                merged[key] = value;
        }
        return BackendHost.StartAsync(connectionString, settings: merged, useTestServer: useTestServer,
            configureServices: configureServices, configureLogging: configureLogging);
    }

    private static Task<HttpResponseMessage> SendSessionAsync(HttpClient client, string token,
        string? bodyJson = null, string? forwardedFor = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/session");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (forwardedFor is not null)
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        if (bodyJson is not null)
            request.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
        return client.SendAsync(request);
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class FakeWebAppUserCodeProvider : IWebAppUserCodeProvider
    {
        private readonly List<UserCodedAssignment> _assignments = [];

        public void Add(Guid userId, string code) => _assignments.Add(new UserCodedAssignment(userId, code));

        public Task<IReadOnlyList<UserCodedAssignment>> GetCodesAsync(
            IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UserCodedAssignment>>(
                _assignments.Where(a => userIds.Contains(a.UserId)).ToArray());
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
