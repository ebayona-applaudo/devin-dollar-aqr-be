using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AccessQr.Api.Configuration;
using AccessQr.Catalogs.Commands;
using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.Catalogs.Queries;
using AccessQr.CorporateDirectory;
using AccessQr.CorporateDirectory.Fake;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.HikCentral;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wolverine.Attributes;
using Xunit;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class HikCentralProfileCatalogTests(BackendFixtures fixtures)
{
    private const string Path = "/api/v1/hik-central-profiles";
    private const string Admin = "sysadmin@dollarcity.com";
    private const string Limited = "bo.limited@dollarcity.com";
    private static readonly DateTimeOffset SyncedAt = new(2025, 11, 1, 19, 20, 0, TimeSpan.Zero);

    [Fact]
    public async Task Sync_reconciles_real_mock_levels_records_runs_and_hides_deleted_profiles()
    {
        using var mock = await fixtures.CreateMockClientAsync();
        using var defaults = await mock.PostAsJsonAsync("/mock/reset", new { seed = "default" });
        defaults.EnsureSuccessStatusCode();
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        client.DefaultRequestHeaders.Add("x-offset", "-6");
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        await HikCentralDevelopmentSeed.ApplyAsync(db, scope.ServiceProvider.GetRequiredService<IAuditWriter>(),
            scope.ServiceProvider.GetRequiredService<IUtcClock>());

        try
        {
            using var first = await SyncAsync(client);
            var result = first.RootElement;
            Assert.Equal("SUCCESS", result.GetProperty("status").GetString());
            Assert.Equal(5, result.GetProperty("counters").GetProperty("unchanged").GetInt32());
            var runId = result.GetProperty("runId").GetGuid();
            var run = await db.HikCentralProfileSyncRuns.SingleAsync(row => row.Id == runId);
            Assert.Equal(TimeSpan.Zero, run.EndedAt.Offset);
            Assert.Equal(Admin, run.ActorEmail);
            Assert.Equal(-6, run.OffsetHours);
            Assert.Equal("127.0.0.1", run.OriginIp);
            var audit = await db.Set<AuditRecord>().SingleAsync(row => row.EntityId == runId.ToString());
            var events = app.Services.GetRequiredService<ProfileSyncEvents>();
            await events.Finished(runId).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(run.ActorUserId.ToString(), audit.Actor);
            Assert.Equal(run.OriginIp, audit.IpAddress);
            Assert.Equal("PROFILES_SYNCED", audit.Action);

            using var update = await mock.PostAsJsonAsync("/mock/reset", new { seed = "profile-sync-changes" });
            update.EnsureSuccessStatusCode();
            using var changed = await SyncAsync(client);
            var counters = changed.RootElement.GetProperty("counters");
            Assert.Equal(1, counters.GetProperty("new").GetInt32());
            Assert.Equal(1, counters.GetProperty("updated").GetInt32());
            Assert.Equal(3, counters.GetProperty("unchanged").GetInt32());
            Assert.Equal(1, counters.GetProperty("deleted").GetInt32());
            var names = changed.RootElement.GetProperty("profiles");
            Assert.Equal("Visitantes_Bodega", Assert.Single(names.GetProperty("new").EnumerateArray()).GetString());
            Assert.Equal("Visitantes_Showroom_Nuevo", Assert.Single(names.GetProperty("updated").EnumerateArray()).GetString());
            Assert.Equal("Visitantes_SalaConferencias", Assert.Single(names.GetProperty("deleted").EnumerateArray()).GetString());
            var bodega = await db.HikCentralProfiles.AsNoTracking().SingleAsync(row => row.HikCentralId == "7");
            Assert.Equal("24/7", bodega.SchedulesText);
            Assert.Equal("N/A", await db.HikCentralProfiles.Where(row => row.HikCentralId == "4")
                .Select(row => row.SchedulesText).SingleAsync());
            Assert.True(bodega.CreatedBySync);
            Assert.DoesNotContain((await ReadAsync(client, "WITHOUT_MAIN")).Items,
                row => row.Name == "Visitantes_SalaConferencias");

            using var empty = await mock.PostAsJsonAsync("/mock/reset", new { seed = "empty" });
            empty.EnsureSuccessStatusCode();
            using var cleared = await SyncAsync(client);
            Assert.Equal(5, cleared.RootElement.GetProperty("counters").GetProperty("deleted").GetInt32());
            Assert.Empty((await ReadAsync(client, "WITHOUT_MAIN")).Items);
            Assert.Empty((await ReadAsync(client, "WITH_MAIN")).Items);
            Assert.Empty((await ReadAsync(client, "NO_APPROVER_REQUIRED")).Items);

            using var restored = await mock.PostAsJsonAsync("/mock/reset", new { seed = "default" });
            restored.EnsureSuccessStatusCode();
            using var reactivated = await SyncAsync(client);
            Assert.Equal(5, reactivated.RootElement.GetProperty("counters").GetProperty("new").GetInt32());
            var showroom = await db.HikCentralProfiles.AsNoTracking().SingleAsync(row => row.HikCentralId == "4");
            Assert.Equal(HikCentralProfileSyncState.Active, showroom.SyncState);
            Assert.Null(showroom.DeletedAt);
            Assert.Equal("Visitantes_Showroom", showroom.Name);
            Assert.True(await db.Set<AuditRecord>().AnyAsync(row =>
                row.EntityId == showroom.Id.ToString() && row.Action == "PROFILE_REACTIVATED"));
            await events.Reactivated(showroom.Id).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Empty(await db.ProfileApprovers.ToListAsync());
            Assert.Contains((await ReadAsync(client, "WITHOUT_MAIN")).Items,
                row => row.Name == "Visitantes_SalaReuniones" && row.MainApprover == null && row.BackupApprover == null);
        }
        finally
        {
            using var reset = await mock.PostAsJsonAsync("/mock/reset", new { seed = "default" });
            reset.EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task Sync_rejects_unauthorized_calls_without_recording_a_run()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Limited);
        using var response = await client.PostAsync(Path + "/sync", null);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        Assert.Empty(await db.HikCentralProfileSyncRuns.ToListAsync());
        Assert.True(await db.Set<AuditRecord>().AnyAsync(row =>
            row.Action == "ACCESS_DENIED" && row.AfterJson!.Contains(Path + "/sync")));
    }

    [Theory]
    [InlineData(false, false, "HIKCENTRAL_INVALID_RESPONSE")]
    [InlineData(true, false, "HIKCENTRAL_INVALID_RESPONSE")]
    [InlineData(false, true, "HIKCENTRAL_CONNECTION_INTERRUPTED")]
    public async Task Sync_rejects_incomplete_pages_without_deleting_profiles(bool repeatPage, bool disconnect,
        string errorCode)
    {
        await using var app = await StartAsync(configureServices: services =>
            services.AddHttpClient(nameof(IHikCentralClient))
                .ConfigurePrimaryHttpMessageHandler(() => new IncompletePages(repeatPage, disconnect)));
        using var client = await ClientAsync(app, Admin);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        db.HikCentralProfiles.AddRange(Profile("1", "Local first"), Profile("3", "Local missing from page"));
        await db.SaveChangesAsync();

        using var response = await client.PostAsync(Path + "/sync", null);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(errorCode, (await response.Content.ReadFromJsonAsync<ApiError>())!.Error);
        var profiles = await db.HikCentralProfiles.AsNoTracking().OrderBy(profile => profile.HikCentralId).ToListAsync();
        Assert.Equal(["Local first", "Local missing from page"], profiles.Select(profile => profile.Name));
        Assert.All(profiles, profile => Assert.Equal(HikCentralProfileSyncState.Active, profile.SyncState));
        Assert.Equal(HikCentralSyncResult.Error, (await db.HikCentralProfileSyncRuns.SingleAsync()).Result);
    }

    [Fact]
    public async Task Sync_configuration_rejects_nonvisitor_access_levels_at_startup()
    {
        var error = await Assert.ThrowsAsync<OptionsValidationException>(async () =>
        {
            await using var app = await StartAsync(configureServices: services =>
                services.Configure<HikCentralProfileSyncOptions>(options => options.AccessLevelType = 1));
        });
        Assert.Equal(typeof(HikCentralProfileSyncOptions), error.OptionsType);
        Assert.Contains("Only visitor access levels (type 2) can be synchronized.", error.Failures);
    }

    [Fact]
    public async Task Sync_times_out_atomically_and_a_second_api_reports_conflict()
    {
        var database = fixtures.NewDatabase();
        await using var first = await StartAsync(database);
        await using var second = await StartAsync(database);
        using var firstClient = await ClientAsync(first, Admin);
        using var secondClient = await ClientAsync(second, Admin);
        await using var scope = first.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        db.HikCentralProfiles.Add(Profile("local-only", "Local"));
        await db.SaveChangesAsync();
        await using var connection = new SqlConnection(database);
        await connection.OpenAsync();
        await using var checkLock = connection.CreateCommand();
        checkLock.CommandText = "SELECT APPLOCK_TEST('public', 'HikCentralProfileSync', 'Exclusive', 'Session');";
        await fixtures.MockContainer.PauseAsync();
        try
        {
            var time = Stopwatch.StartNew();
            var pending = firstClient.PostAsync(Path + "/sync", null);
            while ((int)(await checkLock.ExecuteScalarAsync())! == 1 && !pending.IsCompleted)
                await Task.Delay(25);
            using var conflict = await secondClient.PostAsync(Path + "/sync", null);
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Equal("SYNC_IN_PROGRESS", (await conflict.Content.ReadFromJsonAsync<ApiError>())!.Error);

            using var failed = await pending;
            Assert.InRange(time.Elapsed, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(12));
            Assert.Equal(HttpStatusCode.GatewayTimeout, failed.StatusCode);
            var error = (await failed.Content.ReadFromJsonAsync<ApiError>())!;
            Assert.Equal("HIKCENTRAL_SYNC_TIMEOUT", error.Error);
            Assert.Equal("La sincronización tardó demasiado. Vuelva a intentar.", error.Message);
            var run = await db.HikCentralProfileSyncRuns.SingleAsync();
            Assert.Equal(HikCentralSyncResult.Error, run.Result);
            Assert.Equal(error.Error, run.ErrorCode);
            Assert.Equal(error.Message, run.ErrorMessage);
            Assert.Equal((0, 0, 0, 0), (run.NewCount, run.UpdatedCount, run.UnchangedCount, run.DeletedCount));
            Assert.True(await db.Set<AuditRecord>().AnyAsync(row =>
                row.EntityId == run.Id.ToString() && row.Action == "PROFILES_SYNCED"));
            Assert.Equal("Local", (await db.HikCentralProfiles.AsNoTracking().SingleAsync()).Name);
            Assert.Equal(1, await checkLock.ExecuteScalarAsync());
        }
        finally
        {
            await fixtures.MockContainer.UnpauseAsync();
        }
        await SyncAsync(firstClient);
    }

    [Theory]
    [InlineData(true, HttpStatusCode.ServiceUnavailable, "HIKCENTRAL_UNREACHABLE",
        "No se puede establecer conexión con HikCentral. Verifique la configuración de integración y vuelva a intentar.")]
    [InlineData(false, HttpStatusCode.BadGateway, "HIKCENTRAL_AUTH_FAILED",
        "Error de autenticación con HikCentral. Las credenciales pueden estar expiradas. Contacte al administrador de sistemas.")]
    [InlineData(false, HttpStatusCode.BadGateway, "HIKCENTRAL_AUTH_FAILED",
        "Error de autenticación con HikCentral. Las credenciales pueden estar expiradas. Contacte al administrador de sistemas.",
        "0x02401003")]
    public async Task Real_mock_failures_leave_the_last_successful_catalog_intact(bool stopMock, HttpStatusCode status,
        string code, string message, string? userId = null)
    {
        var database = fixtures.NewDatabase();
        await using var app = await StartAsync(database);
        using var client = await ClientAsync(app, Admin);
        await SyncAsync(client);
        var before = await ReadAsync(client, ListHikCentralProfiles.WithoutMain);
        var logs = new SyncLogCapture();
        await using var alternate = stopMock ? null : await StartAsync(database,
            services => services.AddLogging(logging => logging.AddProvider(logs)), appSecret: "incorrect", userId: userId);
        using var alternateClient = alternate is null ? null : await ClientAsync(alternate, Admin);
        if (stopMock)
            await fixtures.MockContainer.StopAsync();
        try
        {
            using var response = await (alternateClient ?? client).PostAsync(Path + "/sync", null);
            Assert.Equal(status, response.StatusCode);
            var error = (await response.Content.ReadFromJsonAsync<ApiError>())!;
            Assert.Equal(code, error.Error);
            Assert.Equal(message, error.Message);
            Assert.DoesNotContain("0x02401003", await response.Content.ReadAsStringAsync());
            if (userId is not null)
            {
                Assert.DoesNotContain(logs.Messages, entry => entry.Contains(userId, StringComparison.Ordinal));
                Assert.Contains(logs.Messages, entry => entry.Contains("[REDACTED]", StringComparison.Ordinal));
            }
            else if (!stopMock)
                Assert.Contains(logs.Messages, entry => entry.Contains("0x02401003", StringComparison.Ordinal));
            var after = await ReadAsync(client, ListHikCentralProfiles.WithoutMain);
            Assert.Equal(before.Sync, after.Sync);
            Assert.Equal(before.Items.Select(p => p.Name), after.Items.Select(p => p.Name));
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
            var run = await db.HikCentralProfileSyncRuns.SingleAsync(run => run.Result == HikCentralSyncResult.Error);
            Assert.Equal(code, run.ErrorCode);
            Assert.Equal(message, run.ErrorMessage);
            var audit = await db.Set<AuditRecord>().SingleAsync(row =>
                row.EntityId == run.Id.ToString() && row.Action == "PROFILES_SYNCED");
            var auditJson = JsonSerializer.Serialize(audit);
            Assert.Contains(code, auditJson);
            Assert.DoesNotContain(BackendFixtures.MockAppKey, auditJson);
            Assert.DoesNotContain(BackendFixtures.MockAppSecret, auditJson);
        }
        finally
        {
            if (stopMock)
                await fixtures.MockContainer.StartAsync();
        }
    }

    private static async Task<JsonDocument> SyncAsync(HttpClient client)
    {
        using var response = await client.PostAsync(Path + "/sync", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonDocument>())!;
    }

    [Fact]
    public async Task Links_existing_account_when_assignment_uses_a_distinct_upn()
    {
        const string mail = "dc.host@dollarcity.com";
        const string upn = "diego.castro@dollarcity.com";
        await using var app = await StartAsync(configureServices: services =>
            services.AddSingleton<ICorporateDirectory>(sp => new FakeCorporateDirectory(
                sp.GetRequiredService<FakeCorporateDirectory>().Users.Select(user =>
                    user.Mail == mail ? user with { UserPrincipalName = upn } : user).ToArray())));
        using var client = await ClientAsync(app, Admin);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        var identity = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var profile = Profile("fixture-upn", "UPN assignment");
        db.HikCentralProfiles.Add(profile);
        await db.SaveChangesAsync();
        var account = await identity.Users.SingleAsync(row => row.Email == mail);

        using var save = await client.PutAsJsonAsync($"{Path}/{profile.Id}/approvers", new { mainEmail = upn });
        save.EnsureSuccessStatusCode();
        var saved = (await save.Content.ReadFromJsonAsync<SavedProfileApprovers>())!;
        Assert.Equal(account.Id, saved.Main.UserId);
        Assert.Equal(mail, saved.Main.Email);
        Assert.False(await identity.Users.AnyAsync(row => row.Email == upn));
    }

    [Fact]
    public async Task Assigns_approvers_via_directory_audits_events_and_refreshes_catalog_without_email()
    {
        await using var app = await StartAsync(configureServices: services =>
        {
            services.AddSingleton<ApproverEventProbe>();
            services.AddSingleton<ICorporateDirectory>(sp =>
            {
                var options = sp.GetRequiredService<IOptions<DirectoryOptions>>().Value;
                var additional = DirectorySeed.Load(DirectorySeed.ResolvePath("directory-approver-camco.json"), options);
                return new FakeCorporateDirectory([.. sp.GetRequiredService<FakeCorporateDirectory>().Users, .. additional]);
            });
        });
        using var client = await ClientAsync(app, Admin);
        using var limited = await ClientAsync(app, Limited);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        var identity = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        await HikCentralDevelopmentSeed.ApplyAsync(db, scope.ServiceProvider.GetRequiredService<IAuditWriter>(),
            scope.ServiceProvider.GetRequiredService<IUtcClock>());

        var directory = Assert.IsType<FakeCorporateDirectory>(app.Services.GetRequiredService<ICorporateDirectory>());
        const string candidates = Path + "/approver-candidates?search=";
        var found = (await client.GetFromJsonAsync<ApproverCandidates>(candidates + "approver"))!;
        Assert.Equal(2, found.Total);
        Assert.Equal(new[] { "approver.backup@dollarcity.com", "approver.main@dollarcity.com" },
            found.Results.Select(row => row.Email));
        Assert.False(Assert.Single((await client.GetFromJsonAsync<ApproverCandidates>(candidates + "ad.disabled"))!.Results).Enabled);
        await Error(await client.GetAsync(candidates + "%20a%20"), HttpStatusCode.BadRequest, "QUERY_TOO_SHORT", "search");

        var assigned = Assert.Single((await ReadAsync(client, "WITH_MAIN")).Items);
        Assert.Equal("Visitantes_SalaReuniones", assigned.Name);
        Assert.Equal("approver.main@dollarcity.com", assigned.MainApprover!.Email);
        Assert.Equal("approver.backup@dollarcity.com", assigned.BackupApprover!.Email);
        var unassigned = (await ReadAsync(client, "WITHOUT_MAIN")).Items;
        var showroom = Assert.Single(unassigned, row => row.Name == "Visitantes_Showroom");
        Assert.Null(showroom.MainApprover);
        Assert.Equal("ad.disabled@dollarcity.com", showroom.BackupApprover!.Email);
        var empty = Assert.Single(unassigned, row => row.MainApprover is null && row.BackupApprover is null);
        var url = $"{Path}/{empty.Id}/approvers";
        var probe = app.Services.GetRequiredService<ApproverEventProbe>();
        using var noChanges = await client.PutAsJsonAsync($"{Path}/{assigned.Id}/approvers", new
        {
            mainEmail = assigned.MainApprover.Email, backupEmail = assigned.BackupApprover.Email, correlationId = "unchanged"
        });
        noChanges.EnsureSuccessStatusCode();
        Assert.False(await db.Set<AuditRecord>().AnyAsync(row => row.CorrelationId == "unchanged"));

        await Error(await limited.GetAsync(candidates + "approver"), HttpStatusCode.Forbidden, "FORBIDDEN", null);
        await Error(await limited.PutAsJsonAsync(url, new { mainEmail = "dc.host@dollarcity.com" }),
            HttpStatusCode.Forbidden, "FORBIDDEN", null);
        Assert.Equal(2, await db.Set<AuditRecord>().CountAsync(row => row.Action == "ACCESS_DENIED"
            && row.AfterJson!.Contains(Path)));
        foreach (var (email, code) in new[]
        {
            ("visitante@gmail.com", "DOMAIN_NOT_ALLOWED"), ("someone@dollarcity.onmicrosoft.com", "DOMAIN_NOT_ALLOWED"),
            ("ad.disabled@dollarcity.com", "USER_INACTIVE_IN_AD"), ("nobody@dollarcity.com", "USER_NOT_FOUND_IN_AD"),
            ("", "MAIN_APPROVER_REQUIRED")
        })
            await Error(await client.PutAsJsonAsync(url, new { mainEmail = email }), HttpStatusCode.BadRequest, code, "mainEmail");
        await Error(await client.PutAsJsonAsync(url, new { mainEmail = "dc.host@dollarcity.com", backupEmail = "DC.HOST@dollarcity.com" }),
            HttpStatusCode.BadRequest, "MAIN_AND_BACKUP_ARE_IDENTICAL", "backupEmail");
        foreach (var reason in Enum.GetValues<DirectoryUnavailableReason>())
        {
            directory.MakeUnavailable(reason);
            await Error(await client.GetAsync(candidates + "approver"), HttpStatusCode.ServiceUnavailable, "DIRECTORY_UNAVAILABLE", null);
            await Error(await client.PutAsJsonAsync(url, new { mainEmail = "dc.host@dollarcity.com" }),
                HttpStatusCode.ServiceUnavailable, "DIRECTORY_UNAVAILABLE", null);
        }
        directory.MakeAvailable();
        Assert.False(await db.ProfileApprovers.AnyAsync(row => row.ProfileId == empty.Id));
        Assert.False(await db.Set<AuditRecord>().AnyAsync(row => row.EntityType == "PROFILE_APPROVERS"));

        using var mail = new HttpClient { BaseAddress = fixtures.Keycloak.MailpitUrl };
        var beforeMail = (await mail.GetFromJsonAsync<JsonElement>("/api/v1/messages")).GetProperty("total").GetInt32();
        var host = await identity.Users.SingleAsync(row => row.Email == "dc.host@dollarcity.com");
        using var save = await client.PutAsJsonAsync(url, new { mainEmail = host.Email, mainId = Guid.Empty, correlationId = "assign-main" });
        save.EnsureSuccessStatusCode();
        var saved = (await save.Content.ReadFromJsonAsync<SavedProfileApprovers>())!;
        Assert.Equal(host.Id, saved.Main.UserId);
        Assert.False(saved.EmailNotification);
        Assert.Null(saved.Backup);
        Assert.Equal("assign-main", saved.CorrelationId);
        Assert.Equal(TimeSpan.Zero, saved.ApproversUpdatedAt.Offset);
        var audit = await db.Set<AuditRecord>().SingleAsync(row => row.CorrelationId == saved.CorrelationId);
        Assert.Equal("APPROVER_ASSIGNMENT", audit.Action);
        Assert.Equal("PROFILE_APPROVERS", audit.EntityType);
        Assert.Contains("\"main\":null", audit.BeforeJson);
        Assert.Contains(host.Email, audit.AfterJson);
        Assert.Contains(Admin, audit.AfterJson);
        var message = await probe.Assigned.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new ApproverAssigned(empty.Id, host.Id, host.Email, ApproverRole.Main, saved.CorrelationId), message);
        Assert.Equal(beforeMail, (await mail.GetFromJsonAsync<JsonElement>("/api/v1/messages")).GetProperty("total").GetInt32());
        var pinned = (await client.GetFromJsonAsync<HikCentralProfileListResult>($"{Path}?Section=WITH_MAIN&PinnedProfileId={assigned.Id}"))!;
        Assert.Equal(new[] { assigned.Id, empty.Id }, pinned.Items.Select(row => row.Id));

        const string camcoEmail = "aprobador.camco@camco.com.sv";
        using var camco = await client.PutAsJsonAsync(url, new { mainEmail = camcoEmail, correlationId = "change-main" });
        camco.EnsureSuccessStatusCode();
        var account = await identity.Users.Include(row => row.Roles).SingleAsync(row => row.Email == camcoEmail);
        Assert.Equal(UserOrigin.Dollarcity, account.Origin);
        Assert.Equal(UserStatus.Active, account.Status);
        Assert.Equal(7, account.Id.Version);
        Assert.Equal("Seguridad", account.Department);
        Assert.Null(account.BusinessCode);
        Assert.Empty(account.Roles);
        Assert.Equal(new ApproverRevoked(empty.Id, host.Id, host.Email, ApproverRole.Main, "change-main"),
            await probe.Revoked.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        var profile = await db.HikCentralProfiles.SingleAsync(row => row.Id == empty.Id);
        profile.SyncState = HikCentralProfileSyncState.DeletedInHikCentral;
        await db.SaveChangesAsync();
        await Error(await client.PutAsJsonAsync(url, new { }), HttpStatusCode.NotFound, "PROFILE_NOT_FOUND", null);

        static async Task Error(HttpResponseMessage response, HttpStatusCode status, string code, string? field)
        {
            using (response)
            {
                Assert.Equal(status, response.StatusCode);
                var error = (await response.Content.ReadFromJsonAsync<ApiError>())!;
                Assert.Equal(code, error.Error);
                Assert.Equal(field, error.Field);
                if (field is not null)
                    Assert.Equal(new ApiFieldError(field, error.Message), Assert.Single(error.Fields));
            }
        }
    }

    [Fact]
    public async Task Lists_seed_and_live_updates_by_section_with_server_paging()
    {
        await using var app = await StartAsync();
        using var client = await ClientAsync(app, Admin);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        db.HikCentralProfiles.AddRange(
            Profile("1", "Pluma"), Profile("2", "Molinete"), Profile("3", "Visitantes_SalaReuniones"),
            Profile("4", "Visitantes_Showroom"), Profile("5", "Visitantes_SalaConferencias"));
        await db.SaveChangesAsync();

        var exempt = await ReadAsync(client, "NO_APPROVER_REQUIRED");
        Assert.Equal("NO_APPROVER_REQUIRED", exempt.Section);
        Assert.Equal(new[] { "Molinete", "Pluma" }, exempt.Items.Select(row => row.Name));
        Assert.All(exempt.Items, row =>
        {
            Assert.Equal("NO_APPROVER_REQUIRED", row.Classification);
            Assert.False(row.RequiresApprover);
        });
        Assert.Null(exempt.Sync.LastSyncedAt);

        var unassigned = await ReadAsync(client, "WITHOUT_MAIN");
        Assert.Equal(new[] { "Visitantes_SalaConferencias", "Visitantes_SalaReuniones", "Visitantes_Showroom" },
            unassigned.Items.Select(row => row.Name));
        Assert.All(unassigned.Items, row =>
        {
            Assert.Equal("WITHOUT_APPROVER", row.Classification);
            Assert.True(row.RequiresApprover);
            Assert.Null(row.MainApprover);
            Assert.Null(row.BackupApprover);
            Assert.Equal(7, row.Id.Version);
        });
        Assert.Equal("N/A", unassigned.Items[0].SchedulesText);
        Assert.Empty((await ReadAsync(client, "WITH_MAIN")).Items);

        var pluma = await db.HikCentralProfiles.SingleAsync(profile => profile.HikCentralId == "1");
        pluma.Name = " PLUMA ";
        var extra = Enumerable.Range(1, 30).Select(index => Profile($"fixture-{index}", $"Test {index:D2}")).ToArray();
        db.HikCentralProfiles.AddRange(extra);
        db.HikCentralProfiles.AddRange(Profile("bodega", "Bodega"), Profile("deleted", "Deleted",
            HikCentralProfileSyncState.DeletedInHikCentral));
        db.HikCentralExemptProfileNames.Add(new HikCentralExemptProfileName { Name = "bodega" });
        db.HikCentralProfileSyncRuns.AddRange(Run(SyncedAt, HikCentralSyncResult.Success),
            Run(SyncedAt.AddDays(1), HikCentralSyncResult.Error));
        await db.SaveChangesAsync();

        var page = await ReadAsync(client, "WITHOUT_MAIN");
        Assert.Equal(new Pagination(1, 10, 33, 4), page.Pagination);
        Assert.Equal(10, page.Items.Length);
        Assert.Equal("Test 01", page.Items[0].Name);
        Assert.Equal(SyncedAt, page.Sync.LastSyncedAt);
        Assert.Equal(TimeSpan.Zero, page.Sync.LastSyncedAt!.Value.Offset);
        var descending = await ReadAsync(client, "WITHOUT_MAIN&Page=2&PageSize=25&SortOrder=desc");
        Assert.Equal(new Pagination(2, 25, 33, 2), descending.Pagination);
        Assert.Equal("Test 08", descending.Items[0].Name);
        var pin = extra[10].Id;
        var pinnedFirst = await ReadAsync(client, $"WITHOUT_MAIN&PinnedProfileId={pin}");
        var pinnedSecond = await ReadAsync(client, $"WITHOUT_MAIN&Page=2&PinnedProfileId={pin}");
        Assert.Equal(pin, pinnedFirst.Items[0].Id);
        Assert.Equal(new[] { pin }.Concat(extra.Select(row => row.Id).Where(id => id != pin)).Take(20),
            pinnedFirst.Items.Concat(pinnedSecond.Items).Select(row => row.Id));
        var liveExempt = await ReadAsync(client, "NO_APPROVER_REQUIRED");
        Assert.Equal(new[] { "Bodega", "Molinete", " PLUMA " }, liveExempt.Items.Select(row => row.Name).OrderBy(name => name.Trim()));
        Assert.Empty((await ReadAsync(client, "WITH_MAIN")).Items);

        await InvalidAsync(client, "", "section");
        await InvalidAsync(client, "?Section=OTHER", "section");
        await InvalidAsync(client, "?Section=WITHOUT_MAIN&SortBy=description", "sortBy");
        await InvalidAsync(client, "?Section=WITHOUT_MAIN&PageSize=20", "pageSize",
            "pageSize must be one of: 10, 25, 50.");
    }

    [Fact]
    public async Task Requires_catalog_permission_before_validation_and_audits_denial()
    {
        await using var app = await StartAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var catalogs = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        catalogs.HikCentralProfiles.AddRange(Profile("1", "Pluma"), Profile("2", "Molinete"));
        await catalogs.SaveChangesAsync();
        using var limited = await ClientAsync(app, Limited);
        Assert.Equal(2, (await ReadAsync(limited, "NO_APPROVER_REQUIRED")).Items.Length);

        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var user = await db.Users.SingleAsync(row => row.Email == "no.role@dollarcity.com");
        var buildings = await db.Permissions.SingleAsync(row =>
            row.Module.Code == "CATALOGS" && row.Action == "READ_BUILDINGS");
        var role = new BackofficeRole("U04.1 buildings only", "", RoleStatus.Active, false, SyncedAt);
        db.BackofficeRoles.Add(role);
        db.RolePermissions.Add(new RolePermission(role.Id, buildings.Id));
        user.AssignRole(role);
        await db.SaveChangesAsync();

        using var denied = await ClientAsync(app, user.Email);
        using var response = await denied.GetAsync(Path);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<ApiError>())!;
        Assert.Equal("No tiene permisos para Ver catálogo de perfiles de HikCentral", error.Message);
        Assert.True(await db.Set<AuditRecord>().AnyAsync(record => record.Actor == user.Id.ToString()
            && record.Action == "ACCESS_DENIED" && record.AfterJson!.Contains(Path)));
    }

    private Task<WebApplication> StartAsync(string? database = null, Action<IServiceCollection>? configureServices = null,
        string appSecret = BackendFixtures.MockAppSecret, string? userId = null) =>
        BackendHost.StartAsync(database ?? fixtures.NewDatabase(),
        settings: new Dictionary<string, string?>
        {
            ["Auth:Authority"] = fixtures.Keycloak.Authority,
            ["HikCentral:BaseUrl"] = fixtures.MockBaseUrl.ToString(),
            ["HikCentral:AppKey"] = BackendFixtures.MockAppKey,
            ["HikCentral:AppSecret"] = appSecret,
            ["HikCentral:UserId"] = userId,
            ["HikCentral:TrustDevelopmentCertificate"] = "true",
            ["HikCentralProfileSync:PageSize"] = "2",
            ["HikCentralProfileSync:TimeLimitSeconds"] = "5"
        },
        useTestServer: false, configureServices: configureServices);

    private sealed class SyncLogCapture : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));
    }

    private sealed class IncompletePages(bool repeatPage, bool disconnect) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/version", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { code = "0", data = new { softVersion = "1" } }) };

            var body = (await request.Content!.ReadFromJsonAsync<AccessLevelListRequest>(cancellationToken))!;
            if (disconnect && body.PageNo == 2)
                throw new HttpRequestException("The connection was lost.");
            AccessLevel[] first = [new("1", "Remote first", "", null, null, null), new("2", "Remote second", "", null, null, null)];
            var page = new HikCentralPage<AccessLevel>(4, body.PageNo, body.PageSize, body.PageNo == 1 || repeatPage ? first : []);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { code = "0", data = page }) };
        }
    }

    private async Task<HttpClient> ClientAsync(WebApplication app, string email)
    {
        var token = (await fixtures.Keycloak.SignInEmployeeAsync(email)).Token;
        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("es");
        return client;
    }

    private static async Task<HikCentralProfileListResult> ReadAsync(HttpClient client, string section) =>
        (await client.GetFromJsonAsync<HikCentralProfileListResult>($"{Path}?Section={section}"))!;

    private static async Task InvalidAsync(HttpClient client, string query, string field, string? message = null)
    {
        using var response = await client.GetAsync(Path + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<ApiError>())!;
        Assert.Equal(field, error.Field);
        if (message is not null)
            Assert.Equal(message, error.Message);
    }

    private static HikCentralProfile Profile(string id, string name,
        HikCentralProfileSyncState state = HikCentralProfileSyncState.Active) => new()
    {
        HikCentralId = id, Name = name, SyncState = state, CreatedAt = SyncedAt, UpdatedAt = SyncedAt
    };

    private static HikCentralProfileSyncRun Run(DateTimeOffset endedAt, HikCentralSyncResult result) => new()
    {
        StartedAt = endedAt.AddMinutes(-1), EndedAt = endedAt, Origin = HikCentralSyncOrigin.Scheduled,
        ActorEmail = "system@accessqr", Result = result
    };
}

public sealed class ProfileSyncEvents
{
    internal ConcurrentDictionary<Guid, TaskCompletionSource> FinishedRuns { get; } = new();
    internal ConcurrentDictionary<Guid, TaskCompletionSource> ReactivatedProfiles { get; } = new();

    internal Task Finished(Guid runId) => Completion(FinishedRuns, runId).Task;
    internal Task Reactivated(Guid profileId) => Completion(ReactivatedProfiles, profileId).Task;

    internal static TaskCompletionSource Completion(ConcurrentDictionary<Guid, TaskCompletionSource> events, Guid id) =>
        events.GetOrAdd(id, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
}

public static class ProfileSyncEventHandler
{
    [NonTransactional]
    public static async Task Handle(HikCentralProfileSyncFinished message, ProfileSyncEvents events, CatalogsDbContext db,
        CancellationToken cancellationToken)
    {
        if (await db.HikCentralProfileSyncRuns.AnyAsync(run => run.Id == message.RunId, cancellationToken))
            ProfileSyncEvents.Completion(events.FinishedRuns, message.RunId).TrySetResult();
    }

    [NonTransactional]
    public static async Task Handle(HikCentralProfileReactivated message, ProfileSyncEvents events, CatalogsDbContext db,
        CancellationToken cancellationToken)
    {
        if (await db.HikCentralProfiles.AnyAsync(profile => profile.Id == message.ProfileId
                && profile.SyncState == HikCentralProfileSyncState.Active, cancellationToken))
            ProfileSyncEvents.Completion(events.ReactivatedProfiles, message.ProfileId).TrySetResult();
    }
}

public sealed class ApproverEventProbe
{
    internal TaskCompletionSource<ApproverAssigned> Assigned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource<ApproverRevoked> Revoked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public static class ProfileApproverEventHandler
{
    public static async Task Handle(ApproverAssigned message, ApproverEventProbe probe, CatalogsDbContext db,
        CancellationToken cancellationToken)
    {
        if (await db.ProfileApprovers.AnyAsync(row => row.ProfileId == message.ProfileId && row.UserId == message.UserId,
                cancellationToken))
            probe.Assigned.TrySetResult(message);
    }

    public static void Handle(ApproverRevoked message, ApproverEventProbe probe) => probe.Revoked.TrySetResult(message);
}
