using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AccessQr.Catalogs.Commands;
using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.Catalogs.Queries;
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sync_rejects_incomplete_pages_without_deleting_profiles(bool repeatPage)
    {
        await using var app = await StartAsync(configureServices: services =>
            services.AddHttpClient(nameof(IHikCentralClient))
                .ConfigurePrimaryHttpMessageHandler(() => new IncompletePages(repeatPage)));
        using var client = await ClientAsync(app, Admin);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        db.HikCentralProfiles.AddRange(Profile("1", "Local first"), Profile("3", "Local missing from page"));
        await db.SaveChangesAsync();

        using var response = await client.PostAsync(Path + "/sync", null);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("HIKCENTRAL_UNEXPECTED_ERROR", (await response.Content.ReadFromJsonAsync<ApiError>())!.Error);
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
            Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
            Assert.Equal("HIKCENTRAL_UNEXPECTED_ERROR", (await failed.Content.ReadFromJsonAsync<ApiError>())!.Error);
            var run = await db.HikCentralProfileSyncRuns.SingleAsync();
            Assert.Equal(HikCentralSyncResult.Error, run.Result);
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
    }

    private static async Task<JsonDocument> SyncAsync(HttpClient client)
    {
        using var response = await client.PostAsync(Path + "/sync", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonDocument>())!;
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

    private Task<WebApplication> StartAsync(string? database = null, Action<IServiceCollection>? configureServices = null) =>
        BackendHost.StartAsync(database ?? fixtures.NewDatabase(),
        settings: new Dictionary<string, string?>
        {
            ["Auth:Authority"] = fixtures.Keycloak.Authority,
            ["HikCentral:BaseUrl"] = fixtures.MockBaseUrl.ToString(),
            ["HikCentral:AppKey"] = BackendFixtures.MockAppKey,
            ["HikCentral:AppSecret"] = BackendFixtures.MockAppSecret,
            ["HikCentral:TrustDevelopmentCertificate"] = "true",
            ["HikCentralProfileSync:PageSize"] = "2",
            ["HikCentralProfileSync:TimeLimitSeconds"] = "5"
        },
        useTestServer: false, configureServices: configureServices);

    private sealed class IncompletePages(bool repeatPage) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/version", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { code = "0", data = new { softVersion = "1" } }) };

            var body = (await request.Content!.ReadFromJsonAsync<AccessLevelListRequest>(cancellationToken))!;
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
