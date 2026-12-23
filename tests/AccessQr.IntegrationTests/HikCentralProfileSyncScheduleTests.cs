using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AccessQr.Catalogs.Commands;
using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.SharedKernel.Audit;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wolverine;
using Wolverine.Util;
using Xunit;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class HikCentralProfileSyncScheduleTests(BackendFixtures fixtures)
{
    private const string Schedule = HikCentralProfileSyncScheduleOptions.Section;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(45);

    [Fact]
    public async Task Runtime_schedule_change_replaces_the_pending_occurrence_and_records_a_scheduled_run()
    {
        var database = fixtures.NewDatabase();
        var far = DateTimeOffset.UtcNow.AddHours(12);
        await using var app = await StartAsync(database, far);
        Assert.Equal([Occurrence(far)], await PendingAsync(database));

        var due = Occurrence(DateTimeOffset.UtcNow.AddSeconds(6));
        Reconfigure(app, "DailyTimeUtc", due.ToString("HH:mm:ss"));
        await WaitUntilAsync(async () => (await PendingAsync(database)).SequenceEqual([due]));

        var run = await WaitForRunAsync(app);
        Assert.Equal(HikCentralSyncOrigin.Scheduled, run.Origin);
        Assert.Equal(HikCentralSyncResult.Success, run.Result);
        Assert.Null(run.ActorUserId);
        Assert.Equal("system@accessqr", run.ActorEmail);
        Assert.Equal("system", run.OriginIp);
        Assert.Equal(0, run.OffsetHours);
        Assert.Equal(due, run.ScheduledFor);
        await app.Services.GetRequiredService<ProfileSyncEvents>().Finished(run.Id).WaitAsync(Patience);
        await using var scope = app.Services.CreateAsyncScope();
        var audit = await scope.ServiceProvider.GetRequiredService<CatalogsDbContext>().Set<AuditRecord>()
            .SingleAsync(row => row.EntityId == run.Id.ToString());
        Assert.Equal("PROFILES_SYNCED", audit.Action);
        await WaitUntilAsync(async () => (await PendingAsync(database)).SequenceEqual([due.AddDays(1)]));
    }

    [Fact]
    public async Task Scheduled_run_skips_silently_while_a_manual_sync_holds_the_lock()
    {
        var database = fixtures.NewDatabase();
        var logs = new LogCapture();
        var due = Occurrence(DateTimeOffset.UtcNow.AddSeconds(6));
        await using var manual = new SqlConnection(database);
        await using var app = await StartAsync(database, due, logs: logs);
        await manual.OpenAsync();
        await using (var acquire = manual.CreateCommand())
        {
            acquire.CommandText = "EXEC sp_getapplock 'HikCentralProfileSync', 'Exclusive', 'Session', 0;";
            await acquire.ExecuteNonQueryAsync();
        }

        await WaitUntilAsync(() => Task.FromResult(logs.Contains("another sync is in progress")));
        await WaitUntilAsync(async () => (await PendingAsync(database)).SequenceEqual([due.AddDays(1)]));
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        Assert.Empty(await db.HikCentralProfileSyncRuns.ToListAsync());
        Assert.False(await db.Set<AuditRecord>().AnyAsync(row => row.Action == "PROFILES_SYNCED"));
        Assert.Empty(app.Services.GetRequiredService<ProfileSyncEvents>().FinishedRuns);
        Assert.Single(logs.Messages, message => message.Contains("another sync is in progress"));
    }

    [Fact]
    public async Task HikCentral_outage_records_a_scheduled_error_run_and_the_api_keeps_serving()
    {
        var database = fixtures.NewDatabase();
        var due = Occurrence(DateTimeOffset.UtcNow.AddSeconds(8));
        await using var app = await StartAsync(database, due);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        await fixtures.MockContainer.PauseAsync();
        try
        {
            var run = await WaitForRunAsync(app);
            Assert.Equal(HikCentralSyncOrigin.Scheduled, run.Origin);
            Assert.Equal(HikCentralSyncResult.Error, run.Result);
            Assert.Equal(HikCentralProfileSyncOutcome.Unexpected, run.ErrorCode);
            using var health = await http.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }
        finally
        {
            await fixtures.MockContainer.UnpauseAsync();
        }

        await WaitUntilAsync(async () => (await PendingAsync(database)).SequenceEqual([due.AddDays(1)]));
        var token = (await fixtures.Keycloak.SignInEmployeeAsync("sysadmin@dollarcity.com")).Token;
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var manual = await http.PostAsync("/api/v1/hik-central-profiles/sync", null);
        Assert.Equal(HttpStatusCode.OK, manual.StatusCode);
        Assert.Equal("SUCCESS", (await manual.Content.ReadFromJsonAsync<HikCentralProfileSyncResponse>())!.Status);
    }

    [Fact]
    public async Task Occurrence_delayed_by_downtime_is_skipped_and_the_next_one_stays_scheduled()
    {
        var database = fixtures.NewDatabase();
        var logs = new LogCapture();
        var next = DateTimeOffset.UtcNow.AddHours(12);
        await using var app = await StartAsync(database, next, logs: logs);
        var missed = Occurrence(DateTimeOffset.UtcNow.AddHours(-2));
        await SendAsync(app, bus => bus.ScheduleAsync(new RunScheduledProfileSync(missed), missed).AsTask());

        await WaitUntilAsync(() => Task.FromResult(logs.Contains("minutes late")));
        await WaitUntilAsync(async () => (await PendingAsync(database)).SequenceEqual([Occurrence(next)]));
        await using var scope = app.Services.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<CatalogsDbContext>()
            .HikCentralProfileSyncRuns.ToListAsync());
    }

    [Fact]
    public async Task Lost_occurrence_is_restored_by_the_periodic_check()
    {
        var database = fixtures.NewDatabase();
        var next = Occurrence(DateTimeOffset.UtcNow.AddHours(12));
        await using var app = await StartAsync(database, next, checkInterval: TimeSpan.FromSeconds(1));
        Assert.Equal([next], await PendingAsync(database));

        await using (var connection = new SqlConnection(database))
        {
            await connection.OpenAsync();
            await using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM [messaging].[wolverine_incoming_envelopes] WHERE [message_type] = @type;";
            delete.Parameters.AddWithValue("@type", typeof(RunScheduledProfileSync).ToMessageTypeName());
            Assert.Equal(1, await delete.ExecuteNonQueryAsync());
        }

        await WaitUntilAsync(async () => (await PendingAsync(database)).SequenceEqual([next]));
    }

    [Fact]
    public async Task Periodic_check_keeps_the_occurrence_another_api_scheduled()
    {
        var database = fixtures.NewDatabase();
        var stale = Occurrence(DateTimeOffset.UtcNow.AddHours(12));
        var current = stale.AddHours(1);
        await using var checking = await StartAsync(database, stale, checkInterval: TimeSpan.FromSeconds(1));
        await using var changed = await StartAsync(database, current);
        Assert.Equal([current], await PendingAsync(database));

        await Task.Delay(TimeSpan.FromSeconds(3));

        Assert.Equal([current], await PendingAsync(database));
    }

    [Fact]
    public async Task Two_apis_on_one_database_record_a_single_run_per_due_time()
    {
        var database = fixtures.NewDatabase();
        var due = Occurrence(DateTimeOffset.UtcNow.AddSeconds(10));
        await using var first = await StartAsync(database, due);
        await using var second = await StartAsync(database, due);
        Assert.Equal([due], await PendingAsync(database));

        await WaitForRunAsync(first);
        await WaitUntilAsync(async () => (await PendingAsync(database)).SequenceEqual([due.AddDays(1)]));
        var duplicate = new RunScheduledProfileSync(due);
        await Task.WhenAll(SendAsync(first, bus => bus.InvokeAsync(duplicate)),
            SendAsync(second, bus => bus.InvokeAsync(duplicate)));

        await using var scope = first.Services.CreateAsyncScope();
        var run = await scope.ServiceProvider.GetRequiredService<CatalogsDbContext>()
            .HikCentralProfileSyncRuns.SingleAsync();
        Assert.Equal(due, run.ScheduledFor);
        Assert.Equal([due.AddDays(1)], await PendingAsync(database));
    }

    [Fact]
    public async Task Disabled_schedule_keeps_nothing_pending_and_never_runs()
    {
        var database = fixtures.NewDatabase();
        var due = Occurrence(DateTimeOffset.UtcNow.AddSeconds(4));
        await using var app = await StartAsync(database, due, enabled: false);
        await Task.Delay(due - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(8));

        Assert.Empty(await PendingAsync(database));
        await using var scope = app.Services.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<CatalogsDbContext>()
            .HikCentralProfileSyncRuns.ToListAsync());
    }

    private Task<WebApplication> StartAsync(string database, DateTimeOffset dailyTime, bool enabled = true,
        LogCapture? logs = null, TimeSpan? checkInterval = null) =>
        BackendHost.StartAsync(database,
            settings: new Dictionary<string, string?>
            {
                ["Auth:Authority"] = fixtures.Keycloak.Authority,
                ["HikCentral:BaseUrl"] = fixtures.MockBaseUrl.ToString(),
                ["HikCentral:AppKey"] = BackendFixtures.MockAppKey,
                ["HikCentral:AppSecret"] = BackendFixtures.MockAppSecret,
                ["HikCentral:TrustDevelopmentCertificate"] = "true",
                ["HikCentralProfileSync:TimeLimitSeconds"] = "5",
                [$"{Schedule}:Enabled"] = enabled.ToString(),
                [$"{Schedule}:DailyTimeUtc"] = dailyTime.ToString("HH:mm:ss")
            },
            useTestServer: false,
            configureServices: services => services.AddHostedService(provider =>
                new HikCentralProfileSyncScheduleBootstrap(
                    provider.GetRequiredService<IHikCentralProfileSyncScheduler>(),
                    provider.GetRequiredService<IOptionsMonitor<HikCentralProfileSyncScheduleOptions>>(),
                    provider.GetRequiredService<ILogger<HikCentralProfileSyncScheduleBootstrap>>(),
                    checkInterval)),
            configureLogging: logs is null ? null : logging => logging.AddProvider(logs));

    private static DateTimeOffset Occurrence(DateTimeOffset at) =>
        new(at.Year, at.Month, at.Day, at.Hour, at.Minute, at.Second, TimeSpan.Zero);

    private static async Task SendAsync(WebApplication app, Func<IMessageBus, Task> send)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await send(scope.ServiceProvider.GetRequiredService<IMessageBus>());
    }

    private static void Reconfigure(WebApplication app, string key, string value)
    {
        app.Configuration[$"{Schedule}:{key}"] = value;
        ((IConfigurationRoot)app.Configuration).Reload();
    }

    private static async Task<HikCentralProfileSyncRun> WaitForRunAsync(WebApplication app)
    {
        HikCentralProfileSyncRun? run = null;
        await WaitUntilAsync(async () =>
        {
            await using var scope = app.Services.CreateAsyncScope();
            run = await scope.ServiceProvider.GetRequiredService<CatalogsDbContext>()
                .HikCentralProfileSyncRuns.AsNoTracking().SingleOrDefaultAsync();
            return run is not null;
        });
        return run!;
    }

    private static async Task<DateTimeOffset[]> PendingAsync(string database)
    {
        await using var connection = new SqlConnection(database);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT [execution_time] FROM [messaging].[wolverine_incoming_envelopes]
            WHERE [message_type] = @type AND [status] = N'Scheduled' ORDER BY [execution_time];
            """;
        command.Parameters.AddWithValue("@type", typeof(RunScheduledProfileSync).ToMessageTypeName());
        var pending = new List<DateTimeOffset>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            pending.Add(reader.GetDateTimeOffset(0));
        return [.. pending];
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(Patience);
        while (!await condition())
            await Task.Delay(250, timeout.Token);
    }

    private sealed class LogCapture : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public bool Contains(string text) => Messages.Any(message => message.Contains(text));

        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(RunScheduledProfileSync).FullName ? new CaptureLogger(Messages) : NullLogger;

        public void Dispose() { }

        private static readonly ILogger NullLogger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        private sealed class CaptureLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => messages.Enqueue(formatter(state, exception));
        }
    }
}
