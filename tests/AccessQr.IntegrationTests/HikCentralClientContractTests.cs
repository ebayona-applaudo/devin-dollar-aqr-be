using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AccessQr.Api.HikCentral;
using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.HikCentral;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class HikCentralClientContractTests(BackendFixtures fixtures)
{
    private const string Start = "2021-05-09T15:00:00+08:00";
    private const string End = "2021-05-14T15:00:00+08:00";
    private const string Remark = "SOL-2026-001 visitor 1";

    [Fact]
    public async Task Catalog_development_seed_matches_the_mock_visitor_access_levels()
    {
        await using var backend = await BackendHost.StartAsync(fixtures.NewDatabase());
        await using var scope = backend.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        Assert.Empty(await db.HikCentralProfiles.ToArrayAsync());
        Assert.Equal(new[] { "Molinete", "Pluma" },
            await db.HikCentralExemptProfileNames.OrderBy(row => row.Name).Select(row => row.Name).ToArrayAsync());
        var clock = scope.ServiceProvider.GetRequiredService<IUtcClock>();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
        await HikCentralDevelopmentSeed.ApplyAsync(db, audit, clock);
        await HikCentralDevelopmentSeed.ApplyAsync(db, audit, clock);
        var profiles = await db.HikCentralProfiles.OrderBy(profile => profile.HikCentralId).ToArrayAsync();
        var seedRecords = await db.Set<AuditRecord>().Where(record => record.EntityType == nameof(HikCentralProfile))
            .ToArrayAsync();
        Assert.Equal(5, seedRecords.Length);

        await using var app = await StartClientHostAsync(fixtures.MockBaseUrl);
        var client = app.Services.GetRequiredService<IHikCentralClient>();
        var levels = Success(await client.ListAccessLevelsAsync(new(1, 10, 2)));
        Assert.Equal(5, profiles.Length);
        foreach (var profile in profiles)
        {
            var record = Assert.Single(seedRecords, row => row.EntityId == profile.Id.ToString());
            Assert.Equal("seed", record.Action);
            Assert.Equal(AuditChange.SystemActor, record.Actor);
            Assert.Null(record.BeforeJson);
            using var after = JsonDocument.Parse(record.AfterJson!);
            Assert.Equal(profile.HikCentralId, after.RootElement.GetProperty("hikCentralId").GetString());
            var level = Assert.Single(levels.List, row => row.PrivilegeGroupId == profile.HikCentralId);
            Assert.Equal(level.PrivilegeGroupName, profile.Name);
            Assert.Equal(level.Description, profile.Description);
            var schedule = level.TimeSchedule?.Name;
            Assert.Equal(string.IsNullOrWhiteSpace(schedule) ? "N/A" : schedule, profile.SchedulesText);
            Assert.Equal(level.ElementList?.Count ?? 0, profile.ElementCount);
        }
    }

    [Fact]
    public async Task Signed_port_round_trips_all_seven_operations()
    {
        await using var app = await StartClientHostAsync(fixtures.MockBaseUrl);
        var client = app.Services.GetRequiredService<IHikCentralClient>();

        var version = Success(await client.GetVersionAsync());
        Assert.Equal("VMSPlatform", version.ProduceName);
        Assert.Equal("V3.0.1", version.SoftVersion);

        var levels = Success(await client.ListAccessLevelsAsync(new(1, 10, 2)));
        Assert.Equal(1, levels.PageNo);
        Assert.Equal(10, levels.PageSize);
        Assert.True(levels.Total >= 2);
        var pluma = Assert.Single(levels.List, level => level.PrivilegeGroupName == "Pluma");
        Assert.Equal("1", pluma.PrivilegeGroupId);
        Assert.Equal("1", pluma.TimeSchedule?.IndexCode);
        var element = Assert.Single(pluma.ElementList!);
        Assert.Equal("1", element.Id);
        Assert.Equal(6, element.BaseInfo.ElementType);
        var levelId = Assert.IsType<ReservationLevelId>(pluma.ToReservationLevelId());

        var added = Success(await client.AddReservationAsync(Reservation(levelId)));
        try
        {
            Assert.NotEmpty(added.AppointRecordId);
            Assert.NotEmpty(added.VisitorId);
            Assert.Matches("^[0-9]{4}$", added.AppointCode);
            Assert.StartsWith("iVBORw0KGgo", added.QrCodeImage);

            var request = new ReservationListRequest(1, 100, Start, End, added.AppointCode);
            var page = Success(await client.ListReservationsAsync(request));
            var listed = Assert.Single(page.List, item => item.AppointId == added.AppointRecordId);
            Assert.Equal(0, listed.AppointStatus);
            Assert.Equal(Start, listed.AppointStartTime);
            Assert.Equal(End, listed.AppointEndTime);
            Assert.Equal(added.VisitorId, listed.VisitorInfo.VisitorId);
            Assert.Equal(Remark, listed.VisitorInfo.Remark);
            Assert.Equal(3, listed.AccessInfo.QrCodeValidNum);
            Assert.Equal(levelId.Id, Assert.Single(listed.AccessInfo.AccessLevelList).AccessLevel.Id);

            Assert.Equal("0", Success(await client.GetVisitorStatusAsync(new(added.VisitorId, Start))).Status);
            Assert.Equal(added.QrCodeImage, Success(await client.GetVisitorQrAsync(new(added.VisitorId))).QrCodeInfo.QrCodeImage);
        }
        finally
        {
            Assert.Equal("", Success(await client.DeleteReservationAsync(new(added.AppointRecordId))));
        }

        Assert.DoesNotContain(Success(await client.ListReservationsAsync(new(1, 100, Start, End, added.AppointCode))).List,
            item => item.AppointId == added.AppointRecordId);
    }

    [Theory]
    [InlineData("wrong-signature", HikCentralFailureKind.Configuration, "0x02401003")]
    [InlineData("unknown-level", HikCentralFailureKind.Business, "0x00072202")]
    [InlineData("inverted-window", HikCentralFailureKind.Business, "0x00072002")]
    [InlineData("untrusted-certificate", HikCentralFailureKind.Connection, "HIKCENTRAL_CONNECTION_ERROR")]
    public async Task Classifies_mock_rejections_and_tls_failure(string scenario, HikCentralFailureKind kind, string code)
    {
        var calls = new CallCount();
        await using var app = await StartClientHostAsync(fixtures.MockBaseUrl, calls,
            appSecret: scenario == "wrong-signature" ? "incorrect-test-secret" : BackendFixtures.MockAppSecret,
            trustCertificate: scenario != "untrusted-certificate");
        var client = app.Services.GetRequiredService<IHikCentralClient>();

        if (scenario is "wrong-signature" or "untrusted-certificate")
            Failure(await client.GetVersionAsync(retryConnectionFailures: scenario == "wrong-signature"), kind, code);
        else
            Failure(await client.AddReservationAsync(
                Reservation(new(scenario == "unknown-level" ? 9999 : 1), scenario == "inverted-window" ? Start : End),
                retryConnectionFailures: true), kind, code);
        Assert.Equal(1, calls.Count);
    }

    [Fact]
    public async Task Paused_mock_hits_the_configured_timeout()
    {
        await using var app = await StartClientHostAsync(fixtures.MockBaseUrl, timeout: "00:00:01");
        var client = app.Services.GetRequiredService<IHikCentralClient>();
        await fixtures.MockContainer.PauseAsync();
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            Failure(await client.GetVersionAsync(cancellationToken: deadline.Token), HikCentralFailureKind.Connection, "HIKCENTRAL_TIMEOUT");
        }
        finally
        {
            await fixtures.MockContainer.UnpauseAsync();
        }
    }

    [Theory]
    [InlineData(null, 10)]
    [InlineData("00:00:01", 4)]
    public async Task Readiness_degrades_with_http_200_before_probe_deadline_when_mock_stalls(
        string? healthCheckTimeout, int probeTimeoutSeconds)
    {
        var calls = new CallCount();
        var clock = new ReadinessClock();
        await using var app = await StartClientHostAsync(fixtures.MockBaseUrl, calls, timeout: "00:01:00",
            healthCheckTimeout: healthCheckTimeout, clock: clock);
        using var http = app.GetTestClient();
        await AssertHealthAsync(http, "Healthy");
        await fixtures.MockContainer.PauseAsync();
        try
        {
            clock.AdvancePastCache();
            using var probeDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(probeTimeoutSeconds));
            await AssertHealthAsync(http, "Degraded", probeDeadline.Token);
            Assert.Equal(2, calls.Count);
        }
        finally
        {
            await fixtures.MockContainer.UnpauseAsync();
        }
    }

    [Fact]
    public async Task Readiness_checks_mock_once_and_degrades_with_http_200_when_stopped()
    {
        var calls = new CallCount();
        var clock = new ReadinessClock();
        await using var app = await StartClientHostAsync(fixtures.MockBaseUrl, calls, clock: clock);
        using var http = app.GetTestClient();
        await AssertHealthAsync(http, "Healthy");
        Assert.Equal(1, calls.Count);

        await fixtures.MockContainer.StopAsync();
        try
        {
            var client = app.Services.GetRequiredService<IHikCentralClient>();
            Failure(await client.GetVersionAsync(), HikCentralFailureKind.Connection, "HIKCENTRAL_CONNECTION_ERROR");
            clock.AdvancePastCache();
            await AssertHealthAsync(http, "Degraded");
            Assert.Equal(3, calls.Count);
            using var live = await http.GetAsync("/alive");
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);
            Assert.Equal(3, calls.Count);
        }
        finally
        {
            await fixtures.MockContainer.StartAsync();
        }
    }

    private static async Task AssertHealthAsync(HttpClient http, string status, CancellationToken cancellationToken = default)
    {
        using var response = await http.GetAsync("/health", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var report = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        Assert.Equal(status, report.GetProperty("status").GetString());
        Assert.Equal(status, report.GetProperty("checks").GetProperty("hikcentral").GetString());
    }

    private static ReservationAddRequest Reservation(ReservationLevelId level, string end = End) =>
        new(Start, end, 2, [new(new("Pérez", "Ana", Remark: Remark))], new(3, [new(level)]));

    private static T Success<T>(HikCentralResult<T> result) => Assert.IsType<HikCentralResult<T>.Success>(result).Data;

    private static void Failure<T>(HikCentralResult<T> result, HikCentralFailureKind kind, string code)
    {
        var failure = Assert.IsType<HikCentralResult<T>.Failure>(result);
        Assert.Equal(kind, failure.Kind);
        Assert.Equal(code, failure.Code);
    }

    private static async Task<WebApplication> StartClientHostAsync(Uri url, CallCount? calls = null,
        string appSecret = BackendFixtures.MockAppSecret, bool trustCertificate = true, string timeout = "00:00:04",
        string? healthCheckTimeout = null, TimeProvider? clock = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HikCentral:BaseUrl"] = url.AbsoluteUri,
            ["HikCentral:AppKey"] = BackendFixtures.MockAppKey,
            ["HikCentral:AppSecret"] = appSecret,
            ["HikCentral:TrustDevelopmentCertificate"] = trustCertificate.ToString(),
            ["HikCentral:CallTimeout"] = timeout,
            ["HikCentral:RetryDelays:0"] = "00:00:00"
        });
        if (healthCheckTimeout is not null)
            builder.Configuration["HikCentral:HealthCheckTimeout"] = healthCheckTimeout;
        builder.AddServiceDefaults();
        builder.Services.AddSingleton(clock ?? TimeProvider.System);
        builder.AddHikCentral();
        if (calls is not null)
            builder.Services.AddHttpClient(nameof(IHikCentralClient)).AddHttpMessageHandler(() => new CountingHandler(calls));
        var app = builder.Build();
        app.MapDefaultEndpoints();
        await app.StartAsync();
        return app;
    }

    private sealed class CallCount
    {
        public int Count;
    }

    private sealed class ReadinessClock : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);

        public void AdvancePastCache() => Interlocked.Add(ref _timestamp, TimeSpan.FromSeconds(30).Ticks);
    }

    private sealed class CountingHandler(CallCount calls) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls.Count);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
