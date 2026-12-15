using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using AccessQr.Audit.Persistence;
using AccessQr.CorporateDirectory;
using AccessQr.CorporateDirectory.Fake;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.Notifications;
using AccessQr.Notifications.Domain;
using AccessQr.Notifications.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Xunit;
using Xunit.Abstractions;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class NotificationTests(BackendFixtures fixtures, ITestOutputHelper output)
{
    private const string Sender = "notifications@example.test";
    private static readonly DateTimeOffset Timestamp = new(2026, 12, 10, 3, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task Business_commit_sends_the_rendered_version_and_records_one_attempt_even_when_dispatched_again()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        await SeedTemplateAsync(db);
        var request = Request(offset: -6);
        var messages = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        var id = Assert.Single(await messages.InvokeAsync<Guid[]>(new QueueTestNotification(request)));
        await WaitUntilAsync(async () => await ReadStatusAsync(db, id) == NotificationStatus.Sent);
        await messages.InvokeAsync(new DeliverNotification(id));

        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<SampleDbContext>().Entities.CountAsync());
        var attempt = Assert.Single(await db.Attempts.Where(a => a.NotificationId == id).ToListAsync());
        Assert.Equal("Sent", attempt.Result);
        Assert.Equal("test-event", attempt.Trigger);
        Assert.Equal(1, attempt.TemplateVersion);
        Assert.Equal(TimeSpan.Zero, attempt.AttemptedAt.Offset);
        var audit = await ReadAuditAsync(scope.ServiceProvider, id);
        Assert.Equal(["NOTIFICATION_ENQUEUED", "NOTIFICATION_SENT"], audit);
        var received = await AssertMailAsync(request.Recipient.Address!, "Visita v1 para Ana");
        Assert.Contains("09/12/2026 21:30", received.GetProperty("HTML").GetString());
        Assert.Contains("https://web.example.test", received.GetProperty("HTML").GetString());
        var record = await db.Notifications.AsNoTracking().SingleAsync(n => n.Id == id);
        Assert.Null(db.Entry(record).Property("ProtectedData").CurrentValue);
        output.WriteLine($"Mailpit: From={Sender}; Subject={received.GetProperty("Subject")}; UTC converted to 09/12/2026 21:30");
        output.WriteLine($"SQL Server: Status={record.Status}; Attempt={attempt.Result}; TemplateVersion={attempt.TemplateVersion}; Audit={string.Join(", ", audit)}");
    }

    [Fact]
    public async Task Pending_email_survives_restart_and_keeps_version_one_after_version_two_is_deployed()
    {
        var connectionString = fixtures.NewDatabase();
        var request = Request();
        Guid id;
        await using (var first = await BackendHost.StartAsync(connectionString, settings: Settings()))
        {
            var endpoints = Assert.IsType<EndpointCollection>(
                first.Services.GetRequiredService<IWolverineRuntime>().Endpoints);
            endpoints.LatchAllReceivers();
            await using var scope = first.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
            await SeedTemplateAsync(db);
            var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
            id = Assert.Single(await bus.InvokeAsync<Guid[]>(new QueueTestNotification(request)));
            var pending = await db.Notifications.SingleAsync(n => n.Id == id);
            Assert.Equal(NotificationStatus.Pending, pending.Status);
            var protectedData = Assert.IsType<string>(db.Entry(pending).Property("ProtectedData").CurrentValue);
            Assert.DoesNotContain("not-for-history", protectedData);
            await SeedTemplateAsync(db, version: 2);
            Assert.Empty(await FindMailAsync(request.Recipient.Address!));
            await first.StopAsync();
        }

        await using var restarted = await BackendHost.StartAsync(connectionString, settings: Settings());
        await using var restartedScope = restarted.Services.CreateAsyncScope();
        var restartedDb = restartedScope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        await WaitUntilAsync(async () => await ReadStatusAsync(restartedDb, id) == NotificationStatus.Sent);
        var attempt = await restartedDb.Attempts.SingleAsync(a => a.NotificationId == id);
        Assert.Equal(1, attempt.TemplateVersion);
        var received = await AssertMailAsync(request.Recipient.Address!, "Visita v1 para Ana");
        Assert.Contains("09/12/2026 21:30", received.GetProperty("HTML").GetString());
        Assert.Contains("not-for-history", received.GetProperty("HTML").GetString());
        output.WriteLine($"After restart with template v2 published: {received.GetProperty("Subject")}; attempt version={attempt.TemplateVersion}");
    }

    [Fact]
    public async Task Business_rollback_removes_notification_audit_and_durable_message()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        await SeedTemplateAsync(db);
        var request = Request();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            bus.InvokeAsync<Guid[]>(new QueueTestNotification(request, RollBack: true)));

        Assert.Empty(await db.Notifications.ToListAsync());
        Assert.Empty(await db.Attempts.ToListAsync());
        Assert.Empty(await db.Set<AuditRecord>().Where(r => r.EntityType == "NOTIFICATION").ToListAsync());
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<SampleDbContext>().Entities.CountAsync());
        Assert.Empty(await FindMailAsync(request.Recipient.Address!));
    }

    [Theory]
    [InlineData(false, false, NotificationStatus.Suppressed, "TYPE_DISABLED", "NOTIFICATION_SUPPRESSED")]
    [InlineData(true, true, NotificationStatus.Cancelled, "CANCELLED_BY_PRODUCER", "NOTIFICATION_CANCELLED")]
    public async Task Suppression_and_cancellation_are_audited_without_sending(bool enabled, bool cancel,
        NotificationStatus status, string reason, string action)
    {
        var settings = Settings();
        settings["Email:EnabledTypes:RequestApproved"] = enabled.ToString();
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: settings);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        await SeedTemplateAsync(db);
        var request = Request();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        var id = Assert.Single(await bus.InvokeAsync<Guid[]>(new QueueTestNotification(request, Cancel: cancel)));
        await bus.InvokeAsync(new DeliverNotification(id));

        var item = await db.Notifications.SingleAsync(n => n.Id == id);
        Assert.Equal(status, item.Status);
        Assert.Equal(reason, item.Reason);
        Assert.Equal(["NOTIFICATION_ENQUEUED", action], await ReadAuditAsync(scope.ServiceProvider, id));
        Assert.Empty(await db.Attempts.ToListAsync());
        Assert.Empty(await FindMailAsync(request.Recipient.Address!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task System_administrator_recipients_are_resolved_from_active_membership(bool active)
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        var identity = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var role = await identity.BackofficeRoles.SingleAsync(r => r.Name == "Administrador del Sistema");
        await identity.Users.ExecuteUpdateAsync(update => update.SetProperty(user => user.Status, UserStatus.Inactive));
        var recipients = Enumerable.Range(0, 3).Select(_ => NewAddress()).ToArray();
        foreach (var (recipient, index) in recipients.Select((address, index) => (address, index)))
        {
            var user = new User(recipient, "Nombre", "Apellido", null, UserOrigin.External,
                active && index < 2 ? UserStatus.Active : UserStatus.Inactive);
            user.AssignRole(role);
            identity.Users.Add(user);
        }
        await identity.SaveChangesAsync();
        await SeedTemplateAsync(db);

        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        var idList = await bus.InvokeAsync<Guid[]>(new QueueTestNotification(
            Request() with { Recipient = NotificationRecipient.SystemAdministrators }));
        if (!active)
        {
            var id = Assert.Single(idList);
            var record = await db.Notifications.SingleAsync(n => n.Id == id);
            Assert.Equal(NotificationStatus.Undeliverable, record.Status);
            Assert.Equal("NO_RECIPIENTS", record.Reason);
        }
        else
        {
            Assert.Equal(2, idList.Length);
            foreach (var id in idList)
                await WaitUntilAsync(async () => await ReadStatusAsync(db, id) == NotificationStatus.Sent);
            Assert.Equal(recipients.Take(2).Order(),
                (await db.Attempts.Select(attempt => attempt.Recipient).ToListAsync()).Order());
            foreach (var recipient in recipients.Take(2))
                await AssertMailAsync(recipient, "Visita v1 para Ana");
        }
        Assert.Empty(await FindMailAsync(recipients[2]));
    }

    [Fact]
    public async Task Send_now_returns_result_and_uses_scheduled_job_offset_when_none_is_supplied()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        await SeedTemplateAsync(db, NotificationType.VisitorQrCode);
        var service = scope.ServiceProvider.GetRequiredService<NotificationService>();
        var request = Request(NotificationType.VisitorQrCode);
        var result = await service.SendNowAsync(request);

        Assert.Equal(NotificationStatus.Sent, result.Status);
        var received = await AssertMailAsync(request.Recipient.Address!, "Visita v1 para Ana");
        Assert.Contains("09/12/2026 21:30", received.GetProperty("HTML").GetString());
        Assert.Equal("Sent", (await db.Attempts.SingleAsync()).Result);
    }

    [Fact]
    public async Task Send_now_reports_one_failure_without_retry()
    {
        var settings = Settings();
        settings["Smtp:Host"] = "";
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: settings);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        await SeedTemplateAsync(db, NotificationType.VisitorQrCode);
        var request = Request(NotificationType.VisitorQrCode);
        var result = await scope.ServiceProvider.GetRequiredService<NotificationService>().SendNowAsync(request);

        Assert.Equal(NotificationStatus.PermanentlyFailed, result.Status);
        Assert.Equal("SMTP_NOT_CONFIGURED", result.Reason);
        Assert.Equal("SMTP_NOT_CONFIGURED", (await db.Attempts.SingleAsync()).Error);
        Assert.Equal(["NOTIFICATION_ENQUEUED", "NOTIFICATION_FAILED"], await ReadAuditAsync(scope.ServiceProvider, result.Id));
        Assert.Empty(await FindMailAsync(request.Recipient.Address!));
    }

    [Theory]
    [InlineData("StartTls", "")]
    [InlineData("None", "relay-user")]
    public async Task Send_now_records_when_the_relay_does_not_support_required_security(string security, string username)
    {
        const string reason = "SMTP_CAPABILITY_UNSUPPORTED";
        var settings = Settings();
        settings["Smtp:Security"] = security;
        settings["Smtp:Username"] = username;
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: settings);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        await SeedTemplateAsync(db, NotificationType.VisitorQrCode);
        var request = Request(NotificationType.VisitorQrCode);

        var result = await scope.ServiceProvider.GetRequiredService<NotificationService>().SendNowAsync(request);

        Assert.Equal(NotificationStatus.PermanentlyFailed, result.Status);
        Assert.Equal(reason, result.Reason);
        Assert.Equal(NotificationStatus.PermanentlyFailed, await ReadStatusAsync(db, result.Id));
        Assert.Equal(reason, (await db.Attempts.SingleAsync(a => a.NotificationId == result.Id)).Error);
        Assert.Equal(["NOTIFICATION_ENQUEUED", "NOTIFICATION_FAILED"], await ReadAuditAsync(scope.ServiceProvider, result.Id));
        Assert.Empty(await FindMailAsync(request.Recipient.Address!));
    }

    [Theory]
    [InlineData("ad.disabled@dollarcity.com", "DIRECTORY_ACCOUNT_DISABLED")]
    [InlineData("missing-user@dollarcity.com", "DIRECTORY_ACCOUNT_NOT_FOUND")]
    public async Task Directory_rejections_do_not_send_or_retry(string address, string reason)
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        await SeedTemplateAsync(db);
        var id = Assert.Single(await QueueAsync(scope.ServiceProvider, NotificationRecipient.Email(address)));
        await WaitUntilAsync(async () => await ReadStatusAsync(db, id) == NotificationStatus.Undeliverable);
        var row = await db.Notifications.SingleAsync(n => n.Id == id);
        Assert.Equal(reason, row.Reason);
        Assert.Null(row.NextRetryAt);
        Assert.Empty(await db.Attempts.Where(a => a.NotificationId == id).ToListAsync());
        Assert.Empty(await FindMailAsync(address));
    }

    [Fact]
    public async Task Directory_unavailability_retries_without_marking_mail_degraded()
    {
        const string address = "sysadmin@dollarcity.com";
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: RetrySettings("00:00:03"),
            configureMessaging: PollScheduledMessages);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        await SeedTemplateAsync(db);
        var directory = app.Services.GetRequiredService<FakeCorporateDirectory>();
        directory.MakeUnavailable(DirectoryUnavailableReason.Unreachable);
        var id = Assert.Single(await QueueAsync(scope.ServiceProvider, NotificationRecipient.Email(address)));
        await WaitUntilAsync(async () => await db.Notifications.AnyAsync(n => n.Id == id && n.NextRetryAt != null));
        Assert.Equal(NotificationStatus.Pending, await ReadStatusAsync(db, id));
        Assert.Equal("DIRECTORY_UNAVAILABLE", await db.Attempts.Where(a => a.NotificationId == id).Select(a => a.Error).SingleAsync());
        directory.MakeAvailable();
        await WaitUntilAsync(async () => await ReadStatusAsync(db, id) == NotificationStatus.Sent);
        await AssertMailAsync(address, "Visita v1 para Ana");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mailpit_recovery_delivers_once_with_original_version_even_after_api_restart(bool restartApi)
    {
        var connection = fixtures.NewDatabase();
        var settings = RetrySettings("00:00:08");
        var recipient = NewAddress();
        Guid id;
        DateTimeOffset scheduled;
        await using var first = await BackendHost.StartAsync(connection, settings: settings,
            configureMessaging: PollScheduledMessages);
        await fixtures.Keycloak.Mailpit.StopAsync();
        try
        {
            await using var scope = first.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
            await SeedTemplateAsync(db);
            id = Assert.Single(await QueueAsync(scope.ServiceProvider, NotificationRecipient.Email(recipient)));
            await WaitUntilAsync(async () => await db.Notifications.AnyAsync(n => n.Id == id && n.NextRetryAt != null));
            Assert.Equal(NotificationStatus.Pending, await ReadStatusAsync(db, id));
            Assert.Equal("SMTP_UNAVAILABLE", (await db.Attempts.SingleAsync(a => a.NotificationId == id)).Error);
            scheduled = (await db.Notifications.Where(n => n.Id == id).Select(n => n.NextRetryAt).SingleAsync())!.Value;
            await SeedTemplateAsync(db, version: 2);
            await scope.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync(new DeliverNotification(id));
            if (restartApi)
                await first.StopAsync();
        }
        finally
        {
            await fixtures.Keycloak.Mailpit.StartAsync();
        }

        await using var restarted = restartApi
            ? await BackendHost.StartAsync(connection, settings: settings, configureMessaging: PollScheduledMessages) : null;
        await using var verification = (restarted ?? first).Services.CreateAsyncScope();
        var persisted = verification.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        await WaitUntilAsync(async () => await ReadStatusAsync(persisted, id) == NotificationStatus.Sent);
        var attempts = await persisted.Attempts.Where(a => a.NotificationId == id).OrderBy(a => a.AttemptedAt).ToArrayAsync();
        Assert.Equal(2, attempts.Length);
        Assert.All(attempts, attempt => Assert.Equal(1, attempt.TemplateVersion));
        Assert.True(attempts[1].AttemptedAt >= scheduled);
        await AssertMailAsync(recipient, "Visita v1 para Ana");
        output.WriteLine($"Restart={restartApi}; two attempts at template version 1; retry due at {scheduled:O}, sent at {attempts[1].AttemptedAt:O}");
    }

    [Fact]
    public async Task Exhaustion_notifies_each_active_system_administrator_after_mailpit_recovers()
    {
        var settings = RetrySettings("00:00:01", "00:00:01", "00:00:01", "00:00:06");
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: settings,
            configureMessaging: PollScheduledMessages);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        await SeedTemplateAsync(db);
        var administrators = await SeedAdministratorsAsync(scope.ServiceProvider);
        var recipient = NewAddress();
        await fixtures.Keycloak.Mailpit.StopAsync();
        try
        {
            var id = Assert.Single(await QueueAsync(scope.ServiceProvider, NotificationRecipient.Email(recipient)));
            await WaitUntilAsync(async () => await ReadStatusAsync(db, id) == NotificationStatus.PermanentlyFailed);
            Assert.Equal(5, await db.Attempts.CountAsync(a => a.NotificationId == id));
        }
        finally
        {
            await fixtures.Keycloak.Mailpit.StartAsync();
        }

        foreach (var administrator in administrators.Take(2))
        {
            var mail = await AssertMailAsync(administrator, "No se pudo entregar una notificación de AccessQR");
            Assert.Contains("https://web.example.test", mail.GetProperty("HTML").GetString());
        }
        Assert.Empty(await FindMailAsync(administrators[2]));
        Assert.Empty(await FindMailAsync(recipient));
        Assert.Equal(2, await db.Notifications.CountAsync(n => n.Type == NotificationType.DeliveryPermanentlyFailed));
        output.WriteLine("Five failed attempts; two active System Administrators each received one Spanish exhaustion alert after Mailpit recovered.");
    }

    [Fact]
    public async Task Malformed_recipient_does_not_block_other_recipients()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        await SeedTemplateAsync(db);
        var addresses = new[] { NewAddress(), "ana@@example", NewAddress() };
        var ids = await QueueAsync(scope.ServiceProvider, NotificationRecipient.Emails(addresses));
        Assert.Equal(3, ids.Length);
        var invalid = await db.Notifications.SingleAsync(n => n.Id == ids[1]);
        Assert.Equal(NotificationStatus.Undeliverable, invalid.Status);
        Assert.Equal("INVALID_RECIPIENT", invalid.Reason);
        Assert.Null(invalid.NextRetryAt);
        Assert.False(await db.Attempts.AnyAsync(a => a.NotificationId == invalid.Id));
        foreach (var recipient in new[] { addresses[0], addresses[2] })
            await AssertMailAsync(recipient, "Visita v1 para Ana");
    }

    [Fact]
    public async Task Ten_recipients_share_at_most_three_open_smtp_connections()
    {
        await using var proxy = new SmtpConnectionProbe(fixtures.Keycloak.MailpitHost, fixtures.Keycloak.MailpitSmtpPort);
        var settings = Settings();
        settings["Smtp:Host"] = "127.0.0.1";
        settings["Smtp:Port"] = proxy.Port.ToString();
        settings["Email:MaxConcurrency"] = "3";
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: settings);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        await SeedTemplateAsync(db);
        var recipients = Enumerable.Range(0, 10).Select(_ => NewAddress()).ToArray();
        var ids = await QueueAsync(scope.ServiceProvider, NotificationRecipient.Emails(recipients));
        Assert.Equal(10, ids.Length);
        foreach (var recipient in recipients)
            await AssertMailAsync(recipient, "Visita v1 para Ana");
        await WaitUntilAsync(async () => await db.Notifications.CountAsync(n => ids.Contains(n.Id)
            && n.Status == NotificationStatus.Sent) == 10);
        Assert.Equal(3, proxy.Peak);
        output.WriteLine($"Mailpit received 10 separate emails; peak concurrent SMTP connections: {proxy.Peak}.");
    }

    [Fact]
    public async Task Outage_logs_and_queues_once_per_episode_and_health_remains_http_200()
    {
        var clock = new AdjustableClock();
        var transport = new SwitchableTransport();
        var logs = new EmailLogs();
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: RetrySettings("01:00:00"),
            configureServices: services =>
            {
                services.AddSingleton<IUtcClock>(clock);
                services.AddSingleton<INotificationTransport>(transport);
            },
            configureLogging: logging => logging.AddProvider(logs));
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        await SeedTemplateAsync(db);
        var admins = await SeedAdministratorsAsync(scope.ServiceProvider);
        using var http = app.GetTestClient();

        await SendAsync(NotificationStatus.Pending);
        clock.Advance(TimeSpan.FromMinutes(61));
        await SendAsync(NotificationStatus.Pending);
        await WaitUntilAsync(() => Task.FromResult(logs.Critical.Count == 1));
        await SendAsync(NotificationStatus.Pending);
        Assert.Single(logs.Critical);
        Assert.Equal(admins.Take(2).Order(), (await db.Notifications.Where(n => n.Type == NotificationType.EmailServiceDegraded)
            .Select(n => n.Recipient).ToArrayAsync()).Order());
        await AssertHealthAsync("Degraded");

        transport.Recover();
        await SendAsync(NotificationStatus.Sent);
        await AssertHealthAsync("Healthy");
        transport.Fail();
        await SendAsync(NotificationStatus.Pending);
        clock.Advance(TimeSpan.FromMinutes(61));
        await SendAsync(NotificationStatus.Pending);
        await WaitUntilAsync(() => Task.FromResult(logs.Critical.Count == 2));
        Assert.Equal(4, await db.Notifications.CountAsync(n => n.Type == NotificationType.EmailServiceDegraded));

        async Task SendAsync(NotificationStatus expected)
        {
            var id = Assert.Single(await QueueAsync(scope.ServiceProvider, NotificationRecipient.Email(NewAddress())));
            await WaitUntilAsync(async () => await db.Notifications.AnyAsync(n => n.Id == id && n.Status == expected
                && n.AttemptCount == 1));
        }

        async Task AssertHealthAsync(string status)
        {
            using var response = await http.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(status, body.GetProperty("checks").GetProperty("email").GetString());
        }
    }

    private static Task<Guid[]> QueueAsync(IServiceProvider services, NotificationRecipient recipient) =>
        services.GetRequiredService<IMessageBus>().InvokeAsync<Guid[]>(new QueueTestNotification(
            Request() with { Recipient = recipient }));

    private static async Task<string[]> SeedAdministratorsAsync(IServiceProvider services)
    {
        var identity = services.GetRequiredService<IdentityAccessDbContext>();
        var role = await identity.BackofficeRoles.SingleAsync(r => r.Name == "Administrador del Sistema");
        await identity.Users.ExecuteUpdateAsync(update => update.SetProperty(user => user.Status, UserStatus.Inactive));
        var addresses = Enumerable.Range(0, 3).Select(_ => NewAddress()).ToArray();
        foreach (var (address, index) in addresses.Select((address, index) => (address, index)))
        {
            var user = new User(address, "Nombre", "Apellido", null, UserOrigin.External,
                index < 2 ? UserStatus.Active : UserStatus.Inactive);
            user.AssignRole(role);
            identity.Users.Add(user);
        }
        await identity.SaveChangesAsync();
        return addresses;
    }

    private Dictionary<string, string?> RetrySettings(params string[] delays)
    {
        var settings = Settings();
        for (var i = 0; i < delays.Length; i++)
            settings[$"Email:RetryDelays:{i}"] = delays[i];
        return settings;
    }

    private static void PollScheduledMessages(WolverineOptions options) =>
        options.Durability.ScheduledJobPollingTime = TimeSpan.FromMilliseconds(250);

    private sealed class AdjustableClock : IUtcClock
    {
        private long _offset;
        public DateTimeOffset UtcNow => TimeProvider.System.GetUtcNow().AddTicks(Interlocked.Read(ref _offset));
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _offset, elapsed.Ticks);
    }

    private sealed class SwitchableTransport : INotificationTransport
    {
        private volatile bool _available;
        public void Recover() => _available = true;
        public void Fail() => _available = false;

        public Task<NotificationSendOutcome> SendAsync(string recipient, string subject, string html, InlineQrImage? qr,
            CancellationToken cancellationToken) => Task.FromResult(_available
                ? new NotificationSendOutcome(NotificationSendResult.Sent)
                : new NotificationSendOutcome(NotificationSendResult.TransientFailure, "SMTP_UNAVAILABLE"));
    }

    private sealed class EmailLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Critical { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Sink(categoryName, Critical);
        public void Dispose() { }

        private sealed class Sink(string categoryName, ConcurrentQueue<string> critical) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) =>
                categoryName == typeof(NotificationDelivery).FullName && level == LogLevel.Critical;
            public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(level))
                    critical.Enqueue(formatter(state, exception));
            }
        }
    }

    private sealed class SmtpConnectionProbe : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Task> _connections = [];
        private readonly TaskCompletionSource _threeConnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _accept;
        private int _open;

        public SmtpConnectionProbe(string host, int port)
        {
            _listener.Start();
            _accept = AcceptAsync(host, port);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int Peak { get; private set; }

        private async Task AcceptAsync(string host, int port)
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var open = Interlocked.Increment(ref _open);
                    Peak = Math.Max(Peak, open);
                    if (open == 3)
                        _threeConnected.TrySetResult();
                    _connections.Add(ForwardAsync(client, host, port));
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        }

        private async Task ForwardAsync(TcpClient client, string host, int port)
        {
            using (client)
            using (var server = new TcpClient())
            {
                try
                {
                    await _threeConnected.Task.WaitAsync(_stop.Token);
                    await server.ConnectAsync(host, port, _stop.Token);
                    var upstream = client.GetStream().CopyToAsync(server.GetStream(), _stop.Token);
                    var downstream = server.GetStream().CopyToAsync(client.GetStream(), _stop.Token);
                    await await Task.WhenAny(upstream, downstream);
                    Interlocked.Decrement(ref _open);
                    server.Close();
                    client.Close();
                    try { await Task.WhenAll(upstream, downstream); }
                    catch (IOException) { }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _accept;
            _listener.Stop();
            await Task.WhenAll(_connections);
            _stop.Dispose();
        }
    }

    private Dictionary<string, string?> Settings() => new()
    {
        ["Smtp:Host"] = fixtures.Keycloak.MailpitHost,
        ["Smtp:Port"] = fixtures.Keycloak.MailpitSmtpPort.ToString(),
        ["Smtp:Security"] = "None",
        ["Smtp:SenderAddress"] = Sender,
        ["Smtp:SenderName"] = "AccessQR Pruebas",
        ["Email:BackofficeBaseUrl"] = "https://backoffice.example.test",
        ["Email:WebAppBaseUrl"] = "https://web.example.test"
    };

    private static string NewAddress() => $"{Guid.NewGuid():N}@example.test";

    private static NotificationRequest Request(NotificationType type = NotificationType.RequestApproved, int? offset = null) =>
        new(type, NotificationRecipient.Email(NewAddress()), JsonSerializer.SerializeToElement(new
        {
            name = "Ana", date = Timestamp, activationLink = "https://web.example.test/activate?token=not-for-history"
        }), new NotificationTrigger("operator", "test-event", "notification-test"), offset);

    private static async Task SeedTemplateAsync(NotificationsDbContext db, NotificationType type = NotificationType.RequestApproved,
        int version = 1)
    {
        db.Templates.Add(new NotificationTemplate(type, version, $"Visita v{version} para {{{{name}}}}",
            """
            <p>Visita: {{date}}. <a href="{{baseUrl}}">Abrir</a></p>{{#if activationLink}}<a href="{{activationLink}}">Activar</a>{{/if}}
            """, Timestamp, "test"));
        await db.SaveChangesAsync();
    }

    private static Task<NotificationStatus> ReadStatusAsync(NotificationsDbContext db, Guid id) =>
        db.Notifications.Where(n => n.Id == id).Select(n => n.Status).SingleAsync();

    private static Task<string[]> ReadAuditAsync(IServiceProvider services, Guid id) =>
        services.GetRequiredService<AuditDbContext>().Set<AuditRecord>().Where(r => r.EntityId == id.ToString())
            .OrderBy(r => r.OccurredAtUtc).Select(r => r.Action).ToArrayAsync();

    private async Task<JsonElement> AssertMailAsync(string recipient, string subject)
    {
        JsonElement[] messages = [];
        await WaitUntilAsync(async () => (messages = await FindMailAsync(recipient)).Length > 0);
        var message = Assert.Single(messages);
        using var client = new HttpClient { BaseAddress = fixtures.Keycloak.MailpitUrl };
        var received = await client.GetFromJsonAsync<JsonElement>($"/api/v1/message/{message.GetProperty("ID").GetString()}");
        Assert.Equal(subject, received.GetProperty("Subject").GetString());
        Assert.Equal(Sender, received.GetProperty("From").GetProperty("Address").GetString());
        Assert.Equal("AccessQR Pruebas", received.GetProperty("From").GetProperty("Name").GetString());
        return received;
    }

    private async Task<JsonElement[]> FindMailAsync(string recipient)
    {
        using var client = new HttpClient { BaseAddress = fixtures.Keycloak.MailpitUrl };
        var response = await client.GetFromJsonAsync<JsonElement>($"/api/v1/search?query=to:{Uri.EscapeDataString(recipient)}");
        return response.GetProperty("messages").ValueKind is JsonValueKind.Array
            ? response.GetProperty("messages").EnumerateArray().ToArray() : [];
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        while (!await condition())
            await Task.Delay(100, timeout.Token);
    }
}
