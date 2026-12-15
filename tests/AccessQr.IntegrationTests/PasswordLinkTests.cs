using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AccessQr.Audit.Persistence;
using AccessQr.IdentityAccess.Commands;
using AccessQr.IdentityAccess.Domain;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;
using Xunit;
using Xunit.Abstractions;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class PasswordLinkTests(BackendFixtures fixtures, ITestOutputHelper output)
{
    private const string ResetPath = "/api/v1/auth/password-reset-requests";
    private const string LinkPath = "/api/v1/auth/password-links/";

    [Fact]
    public async Task Activation_and_reset_use_live_Keycloak_and_Mailpit_without_persisting_credentials()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        using var api = app.GetTestClient();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<PasswordLinks>();
        var email = $"password-link-{Guid.NewGuid():N}@example.test";
        var user = new User(email, "Ana", "Pérez", null, UserOrigin.External, UserStatus.Active);
        db.Users.Add(user);

        IssuedPasswordLink activation;
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await db.SaveChangesAsync();
            activation = await service.IssueActivationLink(user.Id);
            await transaction.CommitAsync();
        }
        var activationPath = LinkPath + Token(activation.Url);
        var persistedActivation = await db.PasswordLinks.AsNoTracking().SingleAsync(item => item.UserId == user.Id);
        Assert.Equal(TimeSpan.FromDays(7), persistedActivation.ExpiresAt - persistedActivation.CreatedAt);
        Assert.Equal("ACTIVATION", (await api.GetFromJsonAsync<PasswordLinkInfo>(activationPath))?.Purpose);
        var initialPassword = NewPassword();
        using var activated = await ChangeAsync(api, activationPath, initialPassword);
        Assert.Equal(HttpStatusCode.OK, activated.StatusCode);
        Assert.Equal("USED", (await api.GetFromJsonAsync<PasswordLinkInfo>(activationPath))?.State);
        Assert.NotNull((await db.Users.AsNoTracking().SingleAsync(item => item.Id == user.Id)).FirstPasswordAt);

        using var firstRequest = await api.PostAsJsonAsync(ResetPath, new { email = email.ToUpperInvariant() });
        Assert.Equal(HttpStatusCode.Accepted, firstRequest.StatusCode);
        Assert.Empty(await firstRequest.Content.ReadAsStringAsync());
        var firstReset = await WaitForEmailAsync(email, "Cambio de contraseña – Access QR");
        var firstToken = ExtractToken(firstReset);
        Assert.Equal("RESET", (await api.GetFromJsonAsync<PasswordLinkInfo>(LinkPath + firstToken))?.Purpose);

        using var secondRequest = await api.PostAsJsonAsync(ResetPath, new { email });
        Assert.Equal(HttpStatusCode.Accepted, secondRequest.StatusCode);
        var secondReset = await WaitForEmailAsync(email, "Cambio de contraseña – Access QR", firstReset.GetProperty("ID").GetString());
        var secondToken = ExtractToken(secondReset);
        var resetPath = LinkPath + secondToken;
        Assert.Equal("INVALID", (await api.GetFromJsonAsync<PasswordLinkInfo>(LinkPath + firstToken))?.State);
        Assert.Equal("VALID", (await api.GetFromJsonAsync<PasswordLinkInfo>(resetPath))?.State);
        var persistedReset = await db.PasswordLinks.AsNoTracking()
            .SingleAsync(item => item.UserId == user.Id && item.Purpose == PasswordLinkPurpose.RESET && item.SupersededAt == null);
        Assert.Equal(TimeSpan.FromHours(24), persistedReset.ExpiresAt - persistedReset.CreatedAt);
        await ExpectErrorAsync(api, resetPath, "Dollarcity2026!", "PASSWORD_BANNED_WORD");
        await ExpectErrorAsync(api, resetPath, initialPassword, "PASSWORD_REUSED");
        await ExpectErrorAsync(api, resetPath, "abcdefghij", "PASSWORD_POLICY");

        var newPassword = NewPassword();
        var submissions = await Task.WhenAll(ChangeAsync(api, resetPath, newPassword), ChangeAsync(api, resetPath, newPassword));
        try
        {
            Assert.Single(submissions, response => response.StatusCode == HttpStatusCode.OK);
            var replay = Assert.Single(submissions, response => response.StatusCode == HttpStatusCode.Gone);
            Assert.Equal("LINK_USED", (await replay.Content.ReadFromJsonAsync<ApiError>())?.Error);
        }
        finally
        {
            foreach (var response in submissions)
                response.Dispose();
        }
        Assert.Equal("USED", (await api.GetFromJsonAsync<PasswordLinkInfo>(resetPath))?.State);
        await WaitForEmailAsync(email, "Confirmación de cambio de contraseña – Access QR");

        var audit = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        var payloads = await audit.Set<AuditRecord>()
            .Where(item => item.EntityId == user.Id.ToString() && item.Action == "Cambio de contraseña")
            .Select(item => item.AfterJson!).ToListAsync();
        Assert.Equal(6, payloads.Count);
        foreach (var payload in payloads)
        {
            Assert.DoesNotContain(firstToken, payload);
            Assert.DoesNotContain(secondToken, payload);
            Assert.DoesNotContain(initialPassword, payload);
            Assert.DoesNotContain(newPassword, payload);
        }
        output.WriteLine("Live SQL Server / Keycloak / Mailpit: activation 200; recovery 202 empty; two Spanish reset emails; " +
            "the prior link became INVALID; Keycloak rejected banned and reused passwords; " +
            "concurrent reset returned 200 and 410 LINK_USED; confirmation email received; six credential-free audits.");
    }

    [Fact]
    public async Task Seventh_policy_refusal_disables_the_account_until_the_durable_job_unlocks_it()
    {
        var settings = Settings();
        settings["PasswordLinks:LockDuration"] = "00:00:08";
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: settings, useTestServer: false,
            configureMessaging: options => options.Durability.ScheduledJobPollingTime = TimeSpan.FromMilliseconds(250));
        using var api = new HttpClient { BaseAddress = new Uri(Assert.Single(app.Urls)) };
        using var keycloak = await fixtures.Keycloak.CreateAdminClientAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<PasswordLinks>();
        var user = new User($"locked-{Guid.NewGuid():N}@example.test", "Ana", "Pérez", null,
            UserOrigin.External, UserStatus.Active);
        db.Users.Add(user);
        IssuedPasswordLink activation;
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await db.SaveChangesAsync();
            activation = await service.IssueActivationLink(user.Id);
            await transaction.CommitAsync();
        }
        var path = LinkPath + Token(activation.Url);
        for (var i = 0; i < 6; i++)
            await ExpectErrorAsync(api, path, "abcdefghij", "PASSWORD_POLICY");
        using var seventh = await ChangeAsync(api, path, "abcdefghij");
        Assert.Equal(HttpStatusCode.Locked, seventh.StatusCode);
        Assert.Equal("ACCOUNT_LOCKED", (await seventh.Content.ReadFromJsonAsync<ApiError>())?.Error);
        Assert.Equal("LOCKED", (await api.GetFromJsonAsync<PasswordLinkInfo>(path))?.State);
        var accountPath = $"accessqr/users/{user.KeycloakId}";
        Assert.False((await keycloak.GetFromJsonAsync<JsonElement>(accountPath)).GetProperty("enabled").GetBoolean());

        var records = scope.ServiceProvider.GetRequiredService<AuditDbContext>().LoginRecords.AsNoTracking()
            .Where(item => item.UserId == user.Id);
        Assert.Equal(7, (await records.SingleAsync(item => item.Result == LoginResults.LockoutActivated)).FailedAttempts);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (!await records.AnyAsync(item => item.Result == LoginResults.Unlocked, timeout.Token))
            await timer.WaitForNextTickAsync(timeout.Token);
        Assert.True((await keycloak.GetFromJsonAsync<JsonElement>(accountPath)).GetProperty("enabled").GetBoolean());
        Assert.Equal(LoginUnlockCauses.Expiry, (await records.SingleAsync(item => item.Result == LoginResults.Unlocked)).UnlockCause);
        Assert.Equal("LOCKED", (await api.GetFromJsonAsync<PasswordLinkInfo>(path))?.State);
        output.WriteLine("Live Keycloak: seventh password refusal returned 423 and disabled the account; " +
            "the durable expiry job re-enabled it and audited EXPIRY; the original link remained LOCKED.");
    }

    [Fact]
    public async Task An_administratively_disabled_account_cannot_reset_or_acquire_a_password_link_lock()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        using var api = app.GetTestClient();
        using var keycloak = await fixtures.Keycloak.CreateAdminClientAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<PasswordLinks>();
        var user = new User($"disabled-{Guid.NewGuid():N}@example.test", "Ana", "Pérez", null,
            UserOrigin.External, UserStatus.Active);
        db.Users.Add(user);
        IssuedPasswordLink activation;
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await db.SaveChangesAsync();
            activation = await service.IssueActivationLink(user.Id);
            await transaction.CommitAsync();
        }

        var accountPath = $"accessqr/users/{user.KeycloakId}";
        using var disabled = await keycloak.PutAsJsonAsync(accountPath, new { enabled = false });
        disabled.EnsureSuccessStatusCode();
        await service.RequestResetAsync(new(user.Email, 0, "disabled-account-reset"), default);
        var link = await db.PasswordLinks.AsNoTracking().SingleAsync(item => item.UserId == user.Id);
        Assert.Equal(PasswordLinkPurpose.ACTIVATION, link.Purpose);
        Assert.Null(link.SupersededAt);

        var path = LinkPath + Token(activation.Url);
        using var response = await ChangeAsync(api, path, NewPassword());
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("LINK_INVALID", (await response.Content.ReadFromJsonAsync<ApiError>())?.Error);
        var after = await db.PasswordLinks.AsNoTracking().SingleAsync(item => item.Id == link.Id);
        Assert.Equal(0, after.FailedAttempts);
        Assert.Null(after.UsedAt);
        Assert.Null((await db.Users.AsNoTracking().SingleAsync(item => item.Id == user.Id)).PasswordLinkLockedUntil);
        Assert.False((await keycloak.GetFromJsonAsync<JsonElement>(accountPath)).GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task Unknown_and_malformed_links_return_invalid_without_creating_password_change_audits()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        using var api = app.GetTestClient();
        foreach (var value in new[] { "malformed", new string('A', 43) })
        {
            using var response = await ChangeAsync(api, LinkPath + value, NewPassword());
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("LINK_INVALID", (await response.Content.ReadFromJsonAsync<ApiError>())?.Error);
        }

        await using var scope = app.Services.CreateAsyncScope();
        var audit = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        Assert.False(await audit.Set<AuditRecord>().AnyAsync(item => item.Action == "Cambio de contraseña"));
    }

    [Fact]
    public async Task A_password_accepted_by_Keycloak_consumes_the_link_even_if_brute_force_cleanup_fails()
    {
        var failedClear = new FailBruteForceClear();
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings(),
            configureServices: services => services.AddHttpClient(KeycloakAccounts.ClientName)
                .AddHttpMessageHandler(() => failedClear));
        using var api = app.GetTestClient();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<PasswordLinks>();
        var user = new User($"cleanup-{Guid.NewGuid():N}@example.test", "Ana", "Pérez", null,
            UserOrigin.External, UserStatus.Active);
        db.Users.Add(user);
        IssuedPasswordLink activation;
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await db.SaveChangesAsync();
            activation = await service.IssueActivationLink(user.Id);
            await transaction.CommitAsync();
        }

        var path = LinkPath + Token(activation.Url);
        var password = NewPassword();
        using var changed = await ChangeAsync(api, path, password);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal(1, failedClear.Failures);
        Assert.NotNull((await db.PasswordLinks.AsNoTracking().SingleAsync(item => item.UserId == user.Id)).UsedAt);
        using var replay = await ChangeAsync(api, path, password);
        Assert.Equal(HttpStatusCode.Gone, replay.StatusCode);
        Assert.Equal("LINK_USED", (await replay.Content.ReadFromJsonAsync<ApiError>())?.Error);
    }

    [Fact]
    public async Task Reset_requests_limit_each_ip_and_return_a_localized_429()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings(),
            useTestServer: false);
        using var api = new HttpClient { BaseAddress = new Uri(Assert.Single(app.Urls)) };
        api.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        var statuses = new List<int>();
        for (var i = 0; i < 5; i++)
        {
            using var response = await api.PostAsJsonAsync(ResetPath, new { email = $"unknown-{i}@example.test" });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Empty(await response.Content.ReadAsStringAsync());
            statuses.Add((int)response.StatusCode);
        }

        using var limited = await api.PostAsJsonAsync(ResetPath, new { email = "another@example.test" });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        var error = await limited.Content.ReadFromJsonAsync<ApiError>();
        Assert.Equal("RATE_LIMIT_EXCEEDED", error?.Error);
        Assert.Equal("Too many requests. Please try again later.", error?.Message);
        Assert.NotNull(limited.Headers.RetryAfter);
        statuses.Add((int)limited.StatusCode);
        output.WriteLine($"Kestrel POST {ResetPath} from one IP: {string.Join(", ", statuses)} ({error!.Error}).");
    }

    [Fact]
    public async Task Reset_requests_over_the_email_limit_stay_neutral_without_sending_or_replacing_a_link()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings(),
            useTestServer: false);
        using var api = new HttpClient { BaseAddress = new Uri(Assert.Single(app.Urls)) };
        using var mailpit = new HttpClient { BaseAddress = fixtures.Keycloak.MailpitUrl };
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityAccessDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<PasswordLinks>();
        var user = new User($"throttle-{Guid.NewGuid():N}@example.test", "Ana", "Pérez", null,
            UserOrigin.External, UserStatus.Active);
        db.Users.Add(user);
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await db.SaveChangesAsync();
            await service.IssueActivationLink(user.Id);
            await transaction.CommitAsync();
        }

        var mailIds = new List<string?>();
        string? activeToken = null;
        foreach (var email in new[] { user.Email, user.Email.ToUpperInvariant(), $" {user.Email} " })
        {
            using var response = await api.PostAsJsonAsync(ResetPath, new { email });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Empty(await response.Content.ReadAsStringAsync());
            var mail = await WaitForEmailAsync(user.Email, "Cambio de contraseña – Access QR", [.. mailIds]);
            mailIds.Add(mail.GetProperty("ID").GetString());
            activeToken = ExtractToken(mail);
        }

        var before = await MailCountAsync();
        Assert.Equal(3, before);
        await app.TrackActivity().WaitForMessageToBeReceivedAt<RequestPasswordReset>(app)
            .ExecuteAndWaitAsync(SubmitAboveLimitAsync);
        var after = await MailCountAsync();
        Assert.Equal(before, after);
        var links = await db.PasswordLinks.AsNoTracking().Where(link =>
            link.UserId == user.Id && link.Purpose == PasswordLinkPurpose.RESET).ToListAsync();
        Assert.Equal(3, links.Count);
        Assert.Single(links, link => link.SupersededAt is null);
        var state = (await api.GetFromJsonAsync<PasswordLinkInfo>(LinkPath + activeToken))?.State;
        Assert.Equal("VALID", state);
        output.WriteLine($"Kestrel POST {ResetPath} repeatedly for one email (case/whitespace variants): " +
            $"202, 202, 202, 202; Mailpit reset email count {before} -> {after}; latest link {state}.");

        async Task SubmitAboveLimitAsync(IMessageContext _)
        {
            using var response = await api.PostAsJsonAsync(ResetPath, new { email = user.Email.ToUpperInvariant() });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Empty(await response.Content.ReadAsStringAsync());
        }

        async Task<int> MailCountAsync()
        {
            var search = await mailpit.GetFromJsonAsync<JsonElement>(
                $"/api/v1/search?query=to:{Uri.EscapeDataString(user.Email)}");
            return search.GetProperty("messages").EnumerateArray().Count(
                item => item.GetProperty("Subject").GetString() == "Cambio de contraseña – Access QR");
        }
    }

    [Fact]
    public async Task Recovery_is_neutral_and_only_the_Keycloak_origin_passes_preflight()
    {
        await using var app = await BackendHost.StartAsync(fixtures.NewDatabase(), settings: Settings());
        using var api = app.GetTestClient();
        foreach (var email in new[] { "missing@example.test", "dc.host@dollarcity.com" })
        {
            using var response = await api.PostAsJsonAsync(ResetPath, new { email });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Empty(await response.Content.ReadAsStringAsync());
        }

        using var invalid = await api.PostAsJsonAsync(ResetPath, new { email = "malformed" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("VALIDATION_ERROR", (await invalid.Content.ReadFromJsonAsync<ApiError>())?.Error);
        var keycloakOrigin = fixtures.Keycloak.BaseUrl.GetLeftPart(UriPartial.Authority);
        foreach (var origin in new[] { keycloakOrigin, "http://localhost:5174" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Options, ResetPath);
            request.Headers.Add("Origin", origin);
            request.Headers.Add("Access-Control-Request-Method", "POST");
            request.Headers.Add("Access-Control-Request-Headers", "content-type,x-offset");
            using var response = await api.SendAsync(request);
            Assert.Equal(origin == keycloakOrigin, response.Headers.Contains("Access-Control-Allow-Origin"));
        }
    }

    private Dictionary<string, string?> Settings() => new()
    {
        ["Auth:Authority"] = fixtures.Keycloak.Authority,
        ["Keycloak:BackendClientSecret"] = fixtures.Keycloak.BackendClientSecret,
        ["WebApp:BaseUrl"] = "https://webapp.example.test",
        ["Smtp:Host"] = fixtures.Keycloak.MailpitHost,
        ["Smtp:Port"] = fixtures.Keycloak.MailpitSmtpPort.ToString(),
        ["Smtp:Security"] = "None",
        ["Smtp:SenderAddress"] = "password-links@example.test"
    };

    private async Task<JsonElement> WaitForEmailAsync(string recipient, string subject, params string?[] excluded)
    {
        using var mailpit = new HttpClient { BaseAddress = fixtures.Keycloak.MailpitUrl };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        do
        {
            var search = await mailpit.GetFromJsonAsync<JsonElement>($"/api/v1/search?query=to:{Uri.EscapeDataString(recipient)}", timeout.Token);
            var messages = search.GetProperty("messages");
            var match = messages.ValueKind != JsonValueKind.Array ? null : messages.EnumerateArray()
                .Where(item => item.GetProperty("Subject").GetString() == subject)
                .Select(item => item.GetProperty("ID").GetString()).FirstOrDefault(id => !excluded.Contains(id));
            if (match is not null)
                return await mailpit.GetFromJsonAsync<JsonElement>($"/api/v1/message/{match}", timeout.Token);
        } while (await timer.WaitForNextTickAsync(timeout.Token));
        throw new InvalidOperationException("The expected notification did not arrive.");
    }

    private static string ExtractToken(JsonElement mail)
    {
        var html = WebUtility.HtmlDecode(mail.GetProperty("HTML").GetString() ?? "");
        var match = Regex.Match(html, @"https://webapp\.example\.test/cambiar-contrasena/(?<value>[a-zA-Z0-9_-]{43})");
        Assert.True(match.Success, "The notification should contain a password link.");
        return match.Groups["value"].Value;
    }

    private static async Task ExpectErrorAsync(HttpClient api, string path, string password, string expected)
    {
        using var response = await ChangeAsync(api, path, password);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(expected, (await response.Content.ReadFromJsonAsync<ApiError>())?.Error);
    }

    private static Task<HttpResponseMessage> ChangeAsync(HttpClient api, string path, string password) =>
        api.PostAsJsonAsync(path + "/password", new { newPassword = password, confirmPassword = password });

    private static string Token(string url) => new Uri(url).Segments[^1];

    private static string NewPassword() => "Q!" + RandomNumberGenerator.GetHexString(16) + "9";

    private sealed class FailBruteForceClear : DelegatingHandler
    {
        public int Failures { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Delete
                && request.RequestUri!.AbsolutePath.Contains("/attack-detection/brute-force/users/", StringComparison.Ordinal))
            {
                Failures++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
            return base.SendAsync(request, ct);
        }
    }
}
