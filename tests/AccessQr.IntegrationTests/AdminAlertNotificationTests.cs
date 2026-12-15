using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.Notifications;
using AccessQr.Notifications.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Xunit;

namespace AccessQr.IntegrationTests;

public sealed partial class NotificationTests
{
    [Fact]
    public async Task Directory_alerts_send_once_per_role_and_missing_principal_to_each_active_admin()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        await using var scope = app.Services.CreateAsyncScope();
        await using var parallel = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var identity = services.GetRequiredService<IdentityAccessDbContext>();
        var adminRole = await identity.BackofficeRoles.SingleAsync(role => role.Name == "Administrador del Sistema");
        var first = await identity.Users.SingleAsync(user => user.Email == "sysadmin@dollarcity.com");
        var second = new User(NewAddress(), "Elena", "López", null, UserOrigin.External, UserStatus.Active);
        second.AssignRole(adminRole);
        identity.Users.Add(second);
        await identity.SaveChangesAsync();
        var command = new QueueTestAdminAlert(Person: Deactivation());
        var results = await Task.WhenAll(services.GetRequiredService<IMessageBus>().InvokeAsync<Guid[]>(command),
            parallel.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync<Guid[]>(command));
        Assert.Equal(new[] { 0, 8 }, results.Select(result => result.Length).Order());
        await WaitForAlertsAsync(services, results.SelectMany(result => result).ToArray());

        foreach (var admin in new[] { first, second })
        {
            var mail = await ReadAdminMailAsync(admin.Email, "Alerta: Administrador de edificio dado de baja",
                "Alerta: Edificio sin Administrador Principal – ED-001", "Alerta: Edificio sin Administrador Principal – ED-003",
                "Alerta: Aprobador de perfil HikCentral dado de baja");
            var dropped = mail["Alerta: Administrador de edificio dado de baja"];
            Assert.Contains($"Hola {admin.GivenName}:", dropped);
            Assert.Contains("Andrés Díaz (ad.disabled@dollarcity.com)", dropped);
            Assert.Contains("ED-001 – Centro: Principal (sin Administrador Principal)", dropped);
            Assert.Contains("ED-002 – Norte: Secundario</li>", dropped);
            Assert.Contains("Fecha de detección: 09/12/2026 21:30", dropped);
            Assert.Contains("El edificio ED-003 – Oeste quedó sin Administrador Principal", mail[
                "Alerta: Edificio sin Administrador Principal – ED-003"]);
            var approver = mail["Alerta: Aprobador de perfil HikCentral dado de baja"];
            Assert.Contains("Aprobador no disponible", approver);
            Assert.Contains("P1: Titular (rol vacante)", approver);
            Assert.Contains("P2: Suplente (rol vacante)", approver);
            foreach (var html in mail.Values)
                AssertBackofficeLink(html, "Ir al Backoffice");
        }
        output.WriteLine("Mailpit: two active administrators each received one building drop, two missing principals and one approver drop; duplicate invocation created zero emails.");
    }

    [Fact]
    public async Task Cancelling_person_alerts_waiting_for_a_retry_is_audited_and_prevents_delivery()
    {
        var transport = new SwitchableTransport();
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: RetrySettings("01:00:00"),
            configureServices: services => services.AddSingleton<INotificationTransport>(transport));
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<NotificationsDbContext>();
        var bus = services.GetRequiredService<IMessageBus>();
        var person = Deactivation();
        var ids = await bus.InvokeAsync<Guid[]>(new QueueTestAdminAlert(Person: person));
        Assert.Equal(4, ids.Length);
        await WaitUntilAsync(async () => await db.Notifications.CountAsync(item => ids.Contains(item.Id)
            && item.Status == NotificationStatus.Pending && item.NextRetryAt != null) == ids.Length);
        Assert.Equal(0, await bus.InvokeAsync<int>(new CancelTestDirectoryAlerts(Guid.CreateVersion7())));
        Assert.Equal(ids.Length, await bus.InvokeAsync<int>(new CancelTestDirectoryAlerts(person.PersonId)));
        transport.Recover();
        foreach (var id in ids)
        {
            await bus.InvokeAsync(new DeliverNotification(id, Attempt: 1));
            Assert.Equal(NotificationStatus.Cancelled, await ReadStatusAsync(db, id));
            Assert.Equal(1, await db.Attempts.CountAsync(item => item.NotificationId == id));
            Assert.Equal(["NOTIFICATION_ENQUEUED", "NOTIFICATION_RETRY_SCHEDULED", "NOTIFICATION_CANCELLED"],
                await ReadAuditAsync(services, id));
        }
        output.WriteLine("SQL Server: four alerts cancelled and audited after SMTP failure; replayed retry messages made no additional attempts.");
    }

    [Fact]
    public async Task Distinct_aborted_and_profile_runs_have_independent_alerts()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var admins = await SeedAdministratorsAsync(services);
        var bus = services.GetRequiredService<IMessageBus>();
        var abort = new AbortedDirectoryRun(Guid.CreateVersion7(), Timestamp, 12, 40);
        var sync = new HikCentralProfileSyncRun(Guid.CreateVersion7(), Timestamp.AddHours(22.5), 0, 0, 12, 0);
        var failed = sync with
        {
            Id = Guid.CreateVersion7(),
            Failure = new("HIKCENTRAL_UNEXPECTED_ERROR", "Respuesta inesperada de HikCentral.")
        };
        var first = await bus.InvokeAsync<Guid[]>(new QueueTestAdminAlert(Abort: abort, Sync: sync));
        var second = await bus.InvokeAsync<Guid[]>(new QueueTestAdminAlert(
            Abort: abort with { Id = Guid.CreateVersion7(), WouldRemove = 13 },
            Sync: failed, Manual: new("operador@example.test", 2)));
        Assert.Empty(await bus.InvokeAsync<Guid[]>(new QueueTestAdminAlert(Abort: abort, Sync: sync)));
        Assert.Equal(4, first.Length);
        Assert.Equal(4, second.Length);
        await WaitForAlertsAsync(services, [.. first, .. second]);

        const string aborted = "Alerta: Revisión del directorio corporativo cancelada";
        const string scheduled = "Resultado de sincronización de perfiles HikCentral — 10/12/2026 20:00";
        const string manual = "Resultado de sincronización de perfiles HikCentral — 11/12/2026 04:00";
        foreach (var admin in admins.Take(2))
        {
            var messages = (await FindMailAsync(admin)).Where(item => item.GetProperty("Subject").GetString() == aborted)
                .ToArray();
            Assert.Equal(2, messages.Length);
            var html = await Task.WhenAll(messages.Select(ReadAdminHtmlAsync));
            Assert.Contains(html, item => item.Contains("09/12/2026 21:30 se canceló sin retirar a nadie")
                && item.Contains("12 de 40"));
            Assert.Contains(html, item => item.Contains("13 de 40"));
            foreach (var body in html)
                AssertBackofficeLink(body, "Ir al Backoffice");

            var profiles = await ReadAdminMailAsync(admin, scheduled, manual);
            Assert.Contains("Origen: Programada", profiles[scheduled]);
            Assert.Contains("Perfiles nuevos: 0<br>Perfiles actualizados: 0<br>Perfiles sin cambios: 12<br>Perfiles eliminados: 0",
                profiles[scheduled]);
            Assert.Contains("El catálogo de perfiles no se modificó.", profiles[manual]);
            Assert.Contains("Origen: Manual (operador@example.test)", profiles[manual]);
            Assert.Contains("Error: HIKCENTRAL_UNEXPECTED_ERROR – Respuesta inesperada de HikCentral.", profiles[manual]);
            foreach (var body in profiles.Values)
                AssertBackofficeLink(body, "Ir al Backoffice");
        }
        Assert.Empty(await FindMailAsync(admins[2]));
        output.WriteLine("Mailpit: two aborted runs (12 de 40, 13 de 40), scheduled no-change sync (10/12/2026 20:00), and failed manual sync (11/12/2026 04:00) delivered separately to both active admins.");
    }

    [Fact]
    public async Task Qr_alert_claims_only_new_visitors_and_rolls_back_with_the_producer()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<NotificationsDbContext>();
        var bus = services.GetRequiredService<IMessageBus>();
        var first = new VisitorQrFailure(Guid.CreateVersion7(), "Visitante Uno", null, Timestamp);
        var second = new VisitorQrFailure(Guid.CreateVersion7(), "Visitante Dos", null, Timestamp);
        var third = new VisitorQrFailure(Guid.CreateVersion7(), "Visitante Tres", "HikCentral no disponible.", Timestamp);
        var qr = new RequestQrFailures("SOL-2026-001", "Anfitrión", Timestamp, Timestamp.AddHours(2), 3, [first, second]);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            bus.InvokeAsync<Guid[]>(new QueueTestAdminAlert(Qr: qr, RollBack: true)));
        Assert.Empty(await db.Notifications.ToListAsync());
        var initialIds = await bus.InvokeAsync<Guid[]>(new QueueTestAdminAlert(Qr: qr));
        var laterIds = await bus.InvokeAsync<Guid[]>(new QueueTestAdminAlert(Qr: qr with { Visitors = [first, third] }));
        Assert.Single(initialIds);
        Assert.Single(laterIds);
        Assert.Empty(await bus.InvokeAsync<Guid[]>(new QueueTestAdminAlert(Qr: qr with { Visitors = [first] })));
        await WaitForAlertsAsync(services, [.. initialIds, .. laterIds]);
        Assert.All(await db.Notifications.ToArrayAsync(), item => Assert.Equal("sysadmin@dollarcity.com", item.Recipient));
        var messages = (await FindMailAsync("sysadmin@dollarcity.com"))
            .Where(item => item.GetProperty("Subject").GetString() == "Error al generar QR – Solicitud SOL-2026-001");
        var html = await Task.WhenAll(messages.Select(ReadAdminHtmlAsync));
        Assert.Equal(2, html.Length);
        var initial = Assert.Single(html, body => body.Contains("Visitante Uno"));
        Assert.Contains("Visitante Dos", initial);
        Assert.DoesNotContain("Motivo del error:", initial);
        Assert.Contains("visita 10/12/2026 06:30–08:30", initial);
        var later = Assert.Single(html, body => body.Contains("Visitante Tres"));
        Assert.DoesNotContain("Visitante Uno", later);
        Assert.Contains("Motivo del error: HikCentral no disponible.", later);
        AssertBackofficeLink(later, "Ir a la consola");
        output.WriteLine("Mailpit: SOL-2026-001 QR alert first lists Uno and Dos; the overlapping retry lists only Tres; an already-alerted-only retry queues nothing.");
    }

    [Fact]
    public async Task Admin_alert_without_active_recipients_is_undeliverable_and_not_published()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await services.GetRequiredService<IdentityAccessDbContext>().Users.ExecuteUpdateAsync(
            update => update.SetProperty(user => user.Status, UserStatus.Inactive));
        var ids = await services.GetRequiredService<IMessageBus>().InvokeAsync<Guid[]>(new QueueTestAdminAlert(
            Abort: new(Guid.CreateVersion7(), Timestamp, 12, 40)));
        var record = await services.GetRequiredService<NotificationsDbContext>().Notifications.SingleAsync();
        Assert.Equal(Assert.Single(ids), record.Id);
        Assert.Equal(NotificationStatus.Undeliverable, record.Status);
        Assert.Equal("NO_RECIPIENTS", record.Reason);
        Assert.Equal(["NOTIFICATION_ENQUEUED", "NOTIFICATION_FAILED"], await ReadAuditAsync(services, record.Id));
    }

    private static DirectoryDeactivation Deactivation() =>
        new(Guid.CreateVersion7(), Guid.CreateVersion7(), "Andrés Díaz", "ad.disabled@dollarcity.com", Timestamp);

    private static Task WaitForAlertsAsync(IServiceProvider services, Guid[] ids)
    {
        var db = services.GetRequiredService<NotificationsDbContext>();
        return WaitUntilAsync(async () => await db.Notifications.CountAsync(item => ids.Contains(item.Id)
            && item.Status == NotificationStatus.Sent) == ids.Length);
    }

    private async Task<Dictionary<string, string>> ReadAdminMailAsync(string recipient, params string[] subjects)
    {
        var mail = await FindMailAsync(recipient);
        var result = new Dictionary<string, string>();
        foreach (var subject in subjects)
        {
            var message = Assert.Single(mail, item => item.GetProperty("Subject").GetString() == subject);
            result.Add(subject, await ReadAdminHtmlAsync(message));
        }
        return result;
    }

    private async Task<string> ReadAdminHtmlAsync(JsonElement message)
    {
        using var client = new HttpClient { BaseAddress = fixtures.Keycloak.MailpitUrl };
        var mail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/message/{message.GetProperty("ID").GetString()}");
        Assert.Equal(Sender, mail.GetProperty("From").GetProperty("Address").GetString());
        return WebUtility.HtmlDecode(mail.GetProperty("HTML").GetString())!;
    }

    private static void AssertBackofficeLink(string html, string label)
    {
        Assert.Contains("href=\"https://backoffice.example.test/\"", html);
        Assert.Contains($">{label}</a>", html);
        Assert.Contains(">https://backoffice.example.test/</p>", html);
    }
}
