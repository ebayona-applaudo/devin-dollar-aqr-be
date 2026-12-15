using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessQr.Audit.Persistence;
using AccessQr.Notifications;
using AccessQr.Notifications.Persistence;
using AccessQr.SharedKernel.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Xunit;
using Xunit.Abstractions;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class InvitationNotificationTests(BackendFixtures fixtures, ITestOutputHelper output)
{
    private const string Sender = "notifications@example.test";
    private const string BuildingLink = "https://web.example.test/invitacion/building-example";
    private const string ActivationLink = "https://web.example.test/activate?code=example";

    [Theory]
    [InlineData(NotificationType.BuildingAdministratorInvitation, "building.admin@dollarcity.com",
        BuildingLink, "Invitación a AccessQR – Administrador de edificio", "ED-001 – Centro (Principal)")]
    [InlineData(NotificationType.TenantAdministratorInvitation, "tenant.admin@example.com",
        ActivationLink, "Activa tu cuenta en AccessQR", "Paz y Sol (TNT-001), edificio Centro")]
    [InlineData(NotificationType.ExternalHostInvitation, "ext.host@example.com",
        ActivationLink, "Activa tu cuenta en AccessQR", "Hola Ana Pérez:")]
    public async Task A_committed_invitation_is_delivered_via_Mailpit(NotificationType type, string recipient,
        string link, string subject, string expectedCopy)
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        await using var scope = app.Services.CreateAsyncScope();
        var (db, bus) = Services(scope.ServiceProvider);
        var command = new QueueTestInvitation(type, Guid.NewGuid(), recipient, link);
        var id = await bus.InvokeAsync<Guid>(command);
        await WaitForSentAsync(db, id);

        var mail = Assert.Single(await ReadMailAsync(recipient));
        Assert.Equal(recipient, mail.GetProperty("To")[0].GetProperty("Address").GetString());
        Assert.Equal(Sender, mail.GetProperty("From").GetProperty("Address").GetString());
        Assert.Equal(subject, mail.GetProperty("Subject").GetString());
        var html = Html(mail);
        Assert.Contains(expectedCopy, html);
        Assert.Contains($"href=\"{link}\"", html);
        Assert.Contains("vence el 16/12/2026 21:30", html);
        output.WriteLine($"Mailpit: subject={subject}; recipient={recipient}; expiry=16/12/2026 21:30 (UTC-6).");
    }

    [Fact]
    public async Task Rolling_back_the_business_transaction_removes_the_notification_and_email()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        await using var scope = app.Services.CreateAsyncScope();
        var (db, bus) = Services(scope.ServiceProvider);
        var command = NewHostInvitation() with { RollBack = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => bus.InvokeAsync<Guid>(command));

        Assert.Empty(await db.Notifications.ToListAsync());
        Assert.Empty(await db.Attempts.ToListAsync());
        Assert.Empty(await db.Set<AuditRecord>().Where(record => record.EntityType == "NOTIFICATION").ToListAsync());
        Assert.Empty(await ReadMailAsync(command.Recipient));
    }

    [Fact]
    public async Task Sent_invitation_history_preserves_type_and_version_but_not_the_link()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        await using var scope = app.Services.CreateAsyncScope();
        var (db, bus) = Services(scope.ServiceProvider);
        var command = NewHostInvitation();
        var id = await bus.InvokeAsync<Guid>(command);
        await WaitForSentAsync(db, id);

        var notification = await db.Notifications.SingleAsync(item => item.Id == id);
        var template = await db.Templates.SingleAsync(item => item.Id == notification.TemplateId);
        var attempt = await db.Attempts.SingleAsync(item => item.NotificationId == id);
        Assert.Equal(command.Type, notification.Type);
        Assert.Equal(notification.Type, template.Type);
        Assert.Equal(1, template.Version);
        Assert.Equal(notification.Type, attempt.Type);
        Assert.Equal(1, attempt.TemplateVersion);
        Assert.Equal("Sent", attempt.Result);
        var linkHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(command.Link)));
        Assert.Equal($"EXTERNAL_HOST_INVITATION:{command.UserId:D}:{linkHash}", notification.IdempotencyKey);
        Assert.Null(db.Entry(notification).Property("ProtectedData").CurrentValue);
        Assert.DoesNotContain(command.Link, JsonSerializer.Serialize(notification));
        Assert.DoesNotContain(command.Link, JsonSerializer.Serialize(attempt));

        var audit = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().Set<AuditRecord>()
            .Where(item => item.EntityType == "NOTIFICATION" && item.EntityId == id.ToString())
            .OrderBy(item => item.OccurredAtUtc).ToArrayAsync();
        Assert.Equal(["NOTIFICATION_ENQUEUED", "NOTIFICATION_SENT"], audit.Select(item => item.Action));
        foreach (var record in audit)
        {
            using var after = JsonDocument.Parse(record.AfterJson!);
            Assert.Equal("EXTERNAL_HOST_INVITATION", after.RootElement.GetProperty("Type").GetString());
            Assert.Equal(1, after.RootElement.GetProperty("TemplateVersion").GetInt32());
            Assert.DoesNotContain(command.Link, JsonSerializer.Serialize(record));
        }
        output.WriteLine($"SQL Server: type=EXTERNAL_HOST_INVITATION; version={template.Version}; status={notification.Status}; protected data erased; audit and attempts do not contain the activation link.");
    }

    [Fact]
    public async Task Duplicate_queue_calls_return_the_same_notification_and_send_once()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        await using var scope = app.Services.CreateAsyncScope();
        var (db, bus) = Services(scope.ServiceProvider);
        var command = NewHostInvitation();
        var first = await bus.InvokeAsync<Guid>(command);
        var second = await bus.InvokeAsync<Guid>(command);
        Assert.Equal(first, second);
        await WaitForSentAsync(db, first);

        Assert.Equal(1, await db.Notifications.CountAsync());
        Assert.Equal(1, await db.Attempts.CountAsync());
        Assert.Single(await ReadMailAsync(command.Recipient));
        output.WriteLine("Mailpit: 1 message for 2 identical queue calls.");
    }

    [Fact]
    public async Task A_resend_with_a_new_link_sends_a_second_invitation()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        await using var scope = app.Services.CreateAsyncScope();
        var (db, bus) = Services(scope.ServiceProvider);
        var command = NewHostInvitation();
        var resend = command with { Link = ActivationLink + "-new" };
        var first = await bus.InvokeAsync<Guid>(command);
        var second = await bus.InvokeAsync<Guid>(resend);
        Assert.NotEqual(first, second);
        await WaitForSentAsync(db, first);
        await WaitForSentAsync(db, second);

        var html = (await ReadMailAsync(command.Recipient)).Select(Html).ToArray();
        Assert.Equal(2, html.Length);
        Assert.Single(html, body => body.Contains($"href=\"{command.Link}\""));
        Assert.Single(html, body => body.Contains($"href=\"{resend.Link}\""));
        output.WriteLine("Mailpit: 2 messages for a resend with a new link.");
    }

    private static QueueTestInvitation NewHostInvitation() => new(NotificationType.ExternalHostInvitation,
        Guid.NewGuid(), $"ext.host-{Guid.NewGuid():N}@example.com", ActivationLink);

    private Dictionary<string, string?> Settings() => new()
    {
        ["Smtp:Host"] = fixtures.Keycloak.MailpitHost,
        ["Smtp:Port"] = fixtures.Keycloak.MailpitSmtpPort.ToString(),
        ["Smtp:Security"] = "None",
        ["Smtp:SenderAddress"] = Sender,
        ["Email:WebAppBaseUrl"] = "https://web.example.test",
        ["Email:BackofficeBaseUrl"] = "https://backoffice.example.test"
    };

    private static (NotificationsDbContext Db, IMessageBus Bus) Services(IServiceProvider services) =>
        (services.GetRequiredService<NotificationsDbContext>(), services.GetRequiredService<IMessageBus>());

    private static async Task WaitForSentAsync(NotificationsDbContext db, Guid id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        while (await db.Notifications.Where(item => item.Id == id).Select(item => item.Status)
            .SingleAsync(timeout.Token) != NotificationStatus.Sent)
            await Task.Delay(100, timeout.Token);
    }

    private async Task<JsonElement[]> ReadMailAsync(string recipient)
    {
        using var client = new HttpClient { BaseAddress = fixtures.Keycloak.MailpitUrl };
        var response = await client.GetFromJsonAsync<JsonElement>($"/api/v1/search?query=to:{Uri.EscapeDataString(recipient)}");
        return response.GetProperty("messages") is { ValueKind: JsonValueKind.Array } messages
            ? await Task.WhenAll(messages.EnumerateArray().Select(message =>
                client.GetFromJsonAsync<JsonElement>($"/api/v1/message/{message.GetProperty("ID").GetString()}")))
            : [];
    }

    private static string Html(JsonElement message) => WebUtility.HtmlDecode(message.GetProperty("HTML").GetString()!);
}
