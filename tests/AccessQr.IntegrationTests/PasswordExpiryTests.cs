using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AccessQr.Audit.Commands;
using AccessQr.Audit.Persistence;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.Notifications;
using AccessQr.Notifications.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Xunit;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class PasswordExpiryTests(BackendFixtures fixtures)
{
    private const string BannedPassword = "Dollarcity2027!";
    private const string NewPassword = "Nueva2026!Ok";
    private KeycloakFixture Keycloak => fixtures.Keycloak;

    [Theory]
    [InlineData(91, true)]
    [InlineData(89, false)]
    public async Task Only_expired_external_passwords_require_a_change_before_tokens(int age, bool expired)
    {
        using var admin = await Keycloak.CreateAdminClientAsync();
        var user = await ImportExternalUserAsync(admin, age);
        var signIn = await Keycloak.SignInAsync(user.Email, user.Password, user.OtpSecret,
            clientId: KeycloakFixture.WebAppClient);

        if (expired)
        {
            Assert.Null(signIn.AccessToken);
            Assert.Contains("name=\"password-new\"", signIn.Page);
        }
        else
        {
            Assert.NotNull(signIn.AccessToken);
            Assert.DoesNotContain("name=\"password-new\"", signIn.Page);
        }
    }

    [Fact]
    public async Task Expiry_rejects_reused_and_banned_passwords_then_allows_sign_in_after_the_change()
    {
        using var admin = await Keycloak.CreateAdminClientAsync();
        var user = await ImportExternalUserAsync(admin, 91);
        using var browser = new KeycloakBrowser();
        var signIn = await Keycloak.SignInAsync(browser, user.Email, user.Password, user.OtpSecret,
            clientId: KeycloakFixture.WebAppClient, handleRequiredAction: async step =>
            {
                Assert.Contains("name=\"password-new\"", step.Page);
                var reused = await ChangePasswordAsync(browser, step, user.Password);
                Assert.Null(reused.Code);
                Assert.Contains("últimas", WebUtility.HtmlDecode(reused.Page));
                var banned = await ChangePasswordAsync(browser, reused, BannedPassword);
                Assert.Null(banned.Code);
                Assert.Contains("expresión regular", WebUtility.HtmlDecode(banned.Page));
                return await ChangePasswordAsync(browser, banned, NewPassword);
            });

        Assert.NotNull(signIn.AccessToken);
        var events = await admin.GetFromJsonAsync<JsonElement[]>(
            $"accessqr/events?client={KeycloakFixture.WebAppClient}&user={user.Id}");
        var updates = events!.Where(ev => ev.GetProperty("type").GetString() is "UPDATE_PASSWORD" or "UPDATE_PASSWORD_ERROR").ToArray();
        Assert.Equal(3, updates.Length);
        Assert.Single(updates, ev => ev.GetProperty("type").GetString() == "UPDATE_PASSWORD");
        Assert.All(updates.Where(ev => ev.GetProperty("type").GetString() == "UPDATE_PASSWORD_ERROR"),
            ev => Assert.Equal("password_rejected", ev.GetProperty("error").GetString()));

        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: new Dictionary<string, string?>
        {
            ["Auth:Authority"] = Keycloak.Authority,
            ["Keycloak:BackendClientSecret"] = Keycloak.BackendClientSecret,
            ["Smtp:Host"] = Keycloak.MailpitHost,
            ["Smtp:Port"] = Keycloak.MailpitSmtpPort.ToString(CultureInfo.InvariantCulture),
            ["Smtp:Security"] = "None",
            ["Smtp:SenderAddress"] = "notifications@example.test"
        });
        var identity = new User(user.Email, "Ana", "Pérez", null, UserOrigin.External, UserStatus.Active);
        identity.RecordSignIn(user.Id, DateTimeOffset.UtcNow);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
            db.Users.Add(identity);
            await db.SaveChangesAsync();
        }

        await InvokeSyncAsync(app);
        var records = await ReadChangesAsync(app, identity.Id);
        Assert.Equal(3, records.Length);
        foreach (var record in records)
        {
            var source = Assert.Single(updates, ev => record.CorrelationId == $"keycloak-password:{ev.GetProperty("id").GetString()}");
            var succeeded = source.GetProperty("type").GetString() == "UPDATE_PASSWORD";
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(source.GetProperty("time").GetInt64()), record.OccurredAtUtc);
            Assert.Equal(TimeSpan.Zero, record.OccurredAtUtc.Offset);
            Assert.Equal(source.GetProperty("ipAddress").GetString(), record.IpAddress);
            using var detail = JsonDocument.Parse(record.AfterJson!);
            Assert.Equal(identity.Id, detail.RootElement.GetProperty("userId").GetGuid());
            Assert.Equal(user.Email, detail.RootElement.GetProperty("email").GetString());
            Assert.Equal("EXPIRY", detail.RootElement.GetProperty("purpose").GetString());
            Assert.Equal("Desconocido", detail.RootElement.GetProperty("browser").GetString());
            Assert.Equal(succeeded ? "SUCCESS" : "FAILED", detail.RootElement.GetProperty("result").GetString());
            Assert.Equal(succeeded ? null : "password_rejected", detail.RootElement.GetProperty("reason").GetString());
            Assert.Null(record.BeforeJson);
            Assert.DoesNotContain(user.Password, record.AfterJson);
            Assert.DoesNotContain(BannedPassword, record.AfterJson);
            Assert.DoesNotContain(NewPassword, record.AfterJson);
        }

        await InvokeSyncAsync(app);
        Assert.Equal(records.Select(record => record.Id), (await ReadChangesAsync(app, identity.Id)).Select(record => record.Id));
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
            var notification = await db.Notifications.SingleAsync(item =>
                item.Recipient == user.Email && item.Type == NotificationType.PASSWORD_CHANGED);
            Assert.Equal(-6, notification.OffsetHours);
        }

        using var mail = new HttpClient { BaseAddress = Keycloak.MailpitUrl };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var result = await mail.GetFromJsonAsync<JsonElement>($"/api/v1/search?query=to:{Uri.EscapeDataString(user.Email)}", timeout.Token);
            if (result.GetProperty("messages").ValueKind == JsonValueKind.Array && result.GetProperty("messages").GetArrayLength() > 0)
            {
                var message = Assert.Single(result.GetProperty("messages").EnumerateArray());
                Assert.Equal("Confirmación de cambio de contraseña – Access QR", message.GetProperty("Subject").GetString());
                break;
            }
            await Task.Delay(100, timeout.Token);
        }
    }

    [Fact]
    public async Task Microsoft_sign_in_to_webapp_issues_tokens_without_a_password_change()
    {
        var signIn = await Keycloak.SignInEmployeeAsync("dc.host@dollarcity.com", clientId: KeycloakFixture.WebAppClient);

        Assert.NotNull(signIn.AccessToken);
        Assert.DoesNotContain("name=\"password-new\"", signIn.Page);
    }

    [Fact]
    public async Task A_failed_audit_write_does_not_stop_other_events_and_is_retried()
    {
        using var admin = await Keycloak.CreateAdminClientAsync();
        var user = await ImportExternalUserAsync(admin, 91);
        using var browser = new KeycloakBrowser();
        var signIn = await Keycloak.SignInAsync(browser, user.Email, user.Password, user.OtpSecret,
            clientId: KeycloakFixture.WebAppClient, handleRequiredAction: async step =>
            {
                var reused = await ChangePasswordAsync(browser, step, user.Password);
                return await ChangePasswordAsync(browser, reused, BannedPassword);
            });
        Assert.Null(signIn.AccessToken);
        Assert.Contains("name=\"password-new\"", signIn.Page);

        var fault = new AuditFault(user.Id);
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: new Dictionary<string, string?>
        {
            ["Auth:Authority"] = Keycloak.Authority,
            ["Keycloak:BackendClientSecret"] = Keycloak.BackendClientSecret
        }, configureServices: services => services.AddScoped<IAuditWriter>(provider =>
            new FailOnceAuditWriter(new AuditWriter(provider.GetRequiredService<IUtcClock>()), fault)));

        await InvokeSyncAsync(app);
        Assert.True(fault.Injected);
        var recorded = Assert.Single(await ReadChangesAsync(app, user.Id));
        await InvokeSyncAsync(app);
        var retried = await ReadChangesAsync(app, user.Id);
        Assert.Equal(2, retried.Length);
        Assert.Contains(retried, record => record.Id == recorded.Id);
    }

    private static Task<BrowserStep> ChangePasswordAsync(KeycloakBrowser browser, BrowserStep step, string password) =>
        browser.SubmitAsync(step, new()
        {
            ["password-new"] = password,
            ["password-confirm"] = password,
            ["logout-sessions"] = "on"
        }, KeycloakFixture.WebAppRedirectUri);

    private static async Task InvokeSyncAsync(WebApplication app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMessageBus>()
            .InvokeAsync(new SyncKeycloakLoginEvents(ScheduleNext: false));
    }

    private static Task<AuditRecord[]> ReadChangesAsync(WebApplication app, Guid userId) =>
        ReadChangesAsync(app, userId.ToString());

    private static async Task<AuditRecord[]> ReadChangesAsync(WebApplication app, string userId)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AuditDbContext>().Set<AuditRecord>().AsNoTracking()
            .Where(item => item.EntityId == userId && item.Action == "Cambio de contraseña")
            .OrderBy(item => item.Id).ToArrayAsync();
    }

    private static async Task<ImportedUser> ImportExternalUserAsync(HttpClient admin, int age)
    {
        var email = $"expiry-{Guid.NewGuid():N}@example.test";
        var password = KeycloakFixture.NewPassword();
        var otpSecret = RandomNumberGenerator.GetHexString(20);
        var salt = RandomNumberGenerator.GetBytes(16);
        const int iterations = 210_000;
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA512, 64);
        var createdDate = DateTimeOffset.UtcNow.AddDays(-age).ToUnixTimeMilliseconds();
        using var response = await admin.PostAsJsonAsync("accessqr/partialImport", new
        {
            ifResourceExists = "FAIL",
            users = new[]
            {
                new
                {
                    username = email, email, firstName = "Ana", lastName = "Pérez", enabled = true, emailVerified = true,
                    credentials = new[]
                    {
                        new
                        {
                            type = "password", createdDate,
                            secretData = JsonSerializer.Serialize(new
                            {
                                value = Convert.ToBase64String(hash), salt = Convert.ToBase64String(salt)
                            }),
                            credentialData = JsonSerializer.Serialize(new { algorithm = "pbkdf2-sha512", hashIterations = iterations })
                        },
                        new
                        {
                            type = "otp", createdDate,
                            secretData = JsonSerializer.Serialize(new { value = otpSecret }),
                            credentialData = """{"subType":"totp","digits":6,"counter":0,"period":30,"algorithm":"HmacSHA1"}"""
                        }
                    }
                }
            }
        });
        response.EnsureSuccessStatusCode();
        var imported = await response.Content.ReadFromJsonAsync<JsonElement>();
        return new(imported.GetProperty("results")[0].GetProperty("id").GetString()!, email, password, otpSecret);
    }

    private sealed record ImportedUser(string Id, string Email, string Password, string OtpSecret);

    private sealed class AuditFault(string userId)
    {
        public string UserId { get; } = userId;
        public bool Injected { get; set; }
    }

    private sealed class FailOnceAuditWriter(IAuditWriter inner, AuditFault fault) : IAuditWriter
    {
        public void Append(ModuleDbContext context, AuditChange change)
        {
            inner.Append(context, change);
            if (change.Action == "Cambio de contraseña" && change.EntityId == fault.UserId && !fault.Injected)
            {
                fault.Injected = true;
                throw new InvalidOperationException("Injected audit write failure.");
            }
        }
    }
}
