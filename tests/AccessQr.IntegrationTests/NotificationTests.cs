using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using AccessQr.Audit.Persistence;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.Notifications;
using AccessQr.Notifications.Domain;
using AccessQr.Notifications.Persistence;
using AccessQr.SharedKernel.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
    public async Task Password_reset_uses_seeded_template_and_never_persists_the_link_in_history()
    {
        var connection = fixtures.NewDatabase();
        var recipient = new PasswordEmailRecipient(Guid.NewGuid(), NewAddress(), "Ana", "Pérez");
        var command = new QueueTestPasswordEmail(recipient, Timestamp.AddDays(1), OffsetHours: -6);
        Guid id;
        await using (var first = await BackendHost.StartAsync(connection, settings: Settings()))
        {
            Assert.IsType<EndpointCollection>(first.Services.GetRequiredService<IWolverineRuntime>().Endpoints)
                .LatchAllReceivers();
            await using var scope = first.Services.CreateAsyncScope();
            await using var secondScope = first.Services.CreateAsyncScope();
            var results = await Task.WhenAll(
                scope.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync<PasswordEmailQueueResult>(command),
                secondScope.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync<PasswordEmailQueueResult>(command));
            Assert.All(results, result => Assert.True(result.IsEligible));
            id = Assert.IsType<NotificationResult>(results[0].Notification).Id;
            Assert.Equal(id, results[1].Notification?.Id);

            var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
            var pending = await db.Notifications.AsNoTracking().SingleAsync();
            Assert.Equal(NotificationType.PASSWORD_RESET, pending.Type);
            Assert.Equal(NotificationStatus.Pending, pending.Status);
            var encrypted = Assert.IsType<string>(db.Entry(pending).Property("ProtectedData").CurrentValue);
            Assert.DoesNotContain(QueueTestPasswordEmail.ResetLink, encrypted);
            Assert.Empty(await FindMailAsync(recipient.Email));
            await first.StopAsync();
        }

        await using var restarted = await BackendHost.StartAsync(connection, settings: Settings());
        await using var restartedScope = restarted.Services.CreateAsyncScope();
        var services = restartedScope.ServiceProvider;
        var restartedDb = services.GetRequiredService<NotificationsDbContext>();
        await WaitUntilAsync(async () => await ReadStatusAsync(restartedDb, id) == NotificationStatus.Sent);
        var replay = await services.GetRequiredService<IMessageBus>().InvokeAsync<PasswordEmailQueueResult>(command);
        Assert.Equal(id, replay.Notification?.Id);

        var received = await AssertMailAsync(recipient.Email, "Cambio de contraseña – Access QR");
        var html = received.GetProperty("HTML").GetString()!;
        Assert.Contains($"Hola, Ana {HtmlEncoder.Default.Encode(recipient.LastName)}.", html);
        Assert.Contains("vence el 10/12/2026 21:30", html);
        var encodedLink = HtmlEncoder.Default.Encode(QueueTestPasswordEmail.ResetLink);
        Assert.Equal(encodedLink, Assert.Single(Regex.Matches(html, "href=\"([^\"]+)\"")).Groups[1].Value);
        Assert.Contains($">{encodedLink}</p>", html);
        Assert.DoesNotContain("contraseña temporal", html, StringComparison.OrdinalIgnoreCase);

        var notification = await restartedDb.Notifications.AsNoTracking().SingleAsync();
        Assert.Null(restartedDb.Entry(notification).Property("ProtectedData").CurrentValue);
        var template = await restartedDb.Templates.SingleAsync(t => t.Id == notification.TemplateId);
        Assert.Equal(1, template.Version);
        Assert.Equal("Equipo AccessQR", template.Author);
        var attempt = await restartedDb.Attempts.SingleAsync();
        Assert.Equal(id, attempt.NotificationId);
        Assert.Equal(NotificationType.PASSWORD_RESET, attempt.Type);
        Assert.Equal(template.Version, attempt.TemplateVersion);
        Assert.Equal("Sent", attempt.Result);
        Assert.DoesNotContain(QueueTestPasswordEmail.ResetLink, JsonSerializer.Serialize(attempt));
        var audits = await services.GetRequiredService<AuditDbContext>().Set<AuditRecord>()
            .Where(record => record.EntityId == id.ToString()).OrderBy(record => record.OccurredAtUtc).ToListAsync();
        Assert.Equal(["NOTIFICATION_ENQUEUED", "NOTIFICATION_SENT"], audits.Select(record => record.Action));
        Assert.All(audits, record =>
        {
            Assert.DoesNotContain(QueueTestPasswordEmail.ResetLink, JsonSerializer.Serialize(record));
            using var details = JsonDocument.Parse(record.AfterJson!);
            Assert.Equal("PASSWORD_RESET", details.RootElement.GetProperty("Type").GetString());
            Assert.Equal(1, details.RootElement.GetProperty("TemplateVersion").GetInt32());
        });
        output.WriteLine($"Mailpit: From={Sender}; Subject={received.GetProperty("Subject")}; link present; expiry=10/12/2026 21:30; messages=1");
        output.WriteLine($"SQL Server: Type={notification.Type}; Status={notification.Status}; Version={template.Version}; pending data encrypted, sent payload erased, attempts and audit contain no link");
    }

    [Theory]
    [InlineData(-6, "09:00")]
    [InlineData(null, "09:00")]
    [InlineData(0, "15:00")]
    public async Task Password_confirmation_shows_change_time_and_only_links_to_the_webapp(int? offset, string time)
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        await using var scope = app.Services.CreateAsyncScope();
        var recipient = new PasswordEmailRecipient(Guid.NewGuid(), NewAddress(), "Ana", "Pérez");
        var command = new QueueTestPasswordEmail(recipient, Timestamp.AddHours(11.5), offset, Reset: false);
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        var result = await bus.InvokeAsync<PasswordEmailQueueResult>(command);
        Assert.True(result.IsEligible);
        var id = Assert.IsType<NotificationResult>(result.Notification).Id;
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        await WaitUntilAsync(async () => await ReadStatusAsync(db, id) == NotificationStatus.Sent);
        var replay = await bus.InvokeAsync<PasswordEmailQueueResult>(command);
        Assert.Equal(id, replay.Notification?.Id);

        var received = await AssertMailAsync(recipient.Email, "Confirmación de cambio de contraseña – Access QR");
        var html = received.GetProperty("HTML").GetString()!;
        Assert.Contains($"({recipient.Email}) se cambió el 10/12/2026 {time}", html);
        Assert.Equal("https://web.example.test", Assert.Single(Regex.Matches(html, "href=\"([^\"]+)\"")).Groups[1].Value);
        Assert.DoesNotContain(QueueTestPasswordEmail.ResetLink, html);
        var attempt = await db.Attempts.SingleAsync(a => a.NotificationId == id);
        Assert.Equal(NotificationType.PASSWORD_CHANGED, attempt.Type);
        Assert.Equal(1, attempt.TemplateVersion);
        output.WriteLine($"Mailpit: From={Sender}; Subject={received.GetProperty("Subject")}; changed=10/12/2026 {time}; offset={offset?.ToString() ?? "absent"}; WebApp link only; messages=1");
    }

    [Fact]
    public async Task Password_emails_are_not_created_for_corporate_recipients_or_after_rollback()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        await using var scope = app.Services.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        foreach (var domain in new[] { "DoLlArCiTy.CoM", "camco.com.sv" })
        {
            var recipient = new PasswordEmailRecipient(Guid.NewGuid(), $"dc.host@{domain}", "Ana", "Pérez");
            foreach (var reset in new[] { true, false })
            {
                var result = await bus.InvokeAsync<PasswordEmailQueueResult>(
                    new QueueTestPasswordEmail(recipient, Timestamp, Reset: reset));
                Assert.False(result.IsEligible);
                Assert.Null(result.Notification);
            }
            Assert.Empty(await FindMailAsync(recipient.Email));
        }

        var external = new PasswordEmailRecipient(Guid.NewGuid(), NewAddress(), "Ana", "Pérez");
        await Assert.ThrowsAsync<InvalidOperationException>(() => bus.InvokeAsync<PasswordEmailQueueResult>(
            new QueueTestPasswordEmail(external, Timestamp, RollBack: true)));
        var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
        Assert.Empty(await db.Notifications.ToListAsync());
        Assert.Empty(await db.Attempts.ToListAsync());
        Assert.Empty(await db.Set<AuditRecord>().Where(record => record.EntityType == "NOTIFICATION").ToListAsync());
        Assert.Empty(await FindMailAsync(external.Email));
        output.WriteLine("SQL Server and Mailpit: no notifications for either corporate domain and none after rollback");
    }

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
