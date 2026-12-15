using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AccessQr.Audit.Domain;
using AccessQr.Audit.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Time;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wolverine;
using Wolverine.EntityFrameworkCore;

namespace AccessQr.Audit.Commands;

public sealed class KeycloakEventsOptions
{
    public const string DefaultBackendClientId = "accessqr-backend";
    public const string DefaultTargetClientId = "accessqr-webapp";

    public string Authority { get; set; } = string.Empty;
    public string BackendClientId { get; set; } = DefaultBackendClientId;
    public string BackendClientSecret { get; set; } = string.Empty;
    public string TargetClientId { get; set; } = DefaultTargetClientId;
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(1);
    public TimeSpan LockoutDuration { get; set; } = TimeSpan.FromMinutes(30);
    public string MessagingConnectionString { get; set; } = string.Empty;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Authority) && !string.IsNullOrWhiteSpace(BackendClientSecret);
}

public sealed record SyncKeycloakLoginEvents(bool ScheduleNext = true);

public sealed record KeycloakAdminEvent(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("time")] long Time,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("clientId")] string? ClientId,
    [property: JsonPropertyName("userId")] string? UserId,
    [property: JsonPropertyName("ipAddress")] string? IpAddress,
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("details")] Dictionary<string, string>? Details);

public sealed record KeycloakEventUser(string? Email, string? FirstName, string? LastName);

public interface IKeycloakEventsClient
{
    Task<IReadOnlyList<KeycloakAdminEvent>> GetEventsAsync(
        string? clientId,
        IReadOnlyCollection<string> eventTypes,
        long sinceTimeMs,
        CancellationToken cancellationToken = default);

    Task<KeycloakEventUser?> GetUserAsync(string userId, CancellationToken cancellationToken = default);
}

public sealed class KeycloakEventsClient(
    HttpClient http,
    IOptions<KeycloakEventsOptions> options) : IKeycloakEventsClient
{
    private const int PageSize = 100;

    public async Task<IReadOnlyList<KeycloakAdminEvent>> GetEventsAsync(
        string? clientId,
        IReadOnlyCollection<string> eventTypes,
        long sinceTimeMs,
        CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        var (baseUri, realm) = ParseAuthority(settings.Authority);
        var token = await RequestServiceAccountTokenAsync(baseUri, realm, settings.BackendClientId,
            settings.BackendClientSecret, cancellationToken);

        var collected = new List<KeycloakAdminEvent>();
        var dateFrom = sinceTimeMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(sinceTimeMs).UtcDateTime.ToString("yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture)
            : null;

        for (var first = 0; ; first += PageSize)
        {
            var queryParts = new List<string>
            {
                $"first={first}",
                $"max={PageSize}"
            };
            if (clientId is not null)
                queryParts.Add($"client={Uri.EscapeDataString(clientId)}");
            foreach (var type in eventTypes)
                queryParts.Add($"type={Uri.EscapeDataString(type)}");
            if (dateFrom is not null)
                queryParts.Add($"dateFrom={dateFrom}");

            var requestUri = new Uri(baseUri, $"admin/realms/{Uri.EscapeDataString(realm)}/events?{string.Join("&", queryParts)}");
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await http.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<List<KeycloakAdminEvent>>(cancellationToken) ?? [];
            if (page.Count == 0)
                break;

            var reachedOlderThanCursor = false;
            foreach (var ev in page)
            {
                if (ev.Time < sinceTimeMs)
                {
                    reachedOlderThanCursor = true;
                    continue;
                }
                collected.Add(ev);
            }

            if (page.Count < PageSize || reachedOlderThanCursor)
                break;
        }

        collected.Reverse();
        return collected.OrderBy(ev => ev.Time).ToArray();
    }

    public async Task<KeycloakEventUser?> GetUserAsync(string userId, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        var (baseUri, realm) = ParseAuthority(settings.Authority);
        var token = await RequestServiceAccountTokenAsync(baseUri, realm, settings.BackendClientId,
            settings.BackendClientSecret, cancellationToken);

        var requestUri = new Uri(baseUri, $"admin/realms/{Uri.EscapeDataString(realm)}/users/{Uri.EscapeDataString(userId)}");
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<KeycloakEventUser>(cancellationToken);
    }

    private async Task<string> RequestServiceAccountTokenAsync(
        Uri baseUri,
        string realm,
        string clientId,
        string clientSecret,
        CancellationToken cancellationToken)
    {
        var tokenUri = new Uri(baseUri, $"realms/{Uri.EscapeDataString(realm)}/protocol/openid-connect/token");
        using var response = await http.PostAsync(tokenUri, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret
        }), cancellationToken);
        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return payload.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("Keycloak token response did not contain an access_token.");
    }

    internal static (Uri BaseUri, string Realm) ParseAuthority(string authority)
    {
        const string marker = "/realms/";
        var trimmed = authority.Trim().TrimEnd('/');
        var index = trimmed.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
            throw new InvalidOperationException($"Auth:Authority '{authority}' does not contain '{marker}'.");

        var basePart = trimmed[..index] + "/";
        var realm = trimmed[(index + marker.Length)..].Split('/', StringSplitOptions.RemoveEmptyEntries)[0];
        return (new Uri(basePart, UriKind.Absolute), realm);
    }
}

public sealed record MappedKeycloakLoginEvent(
    string EventId,
    string Email,
    string Platform,
    string AuthenticationMethod,
    string Result,
    DateTimeOffset OccurredAtUtc,
    string IpAddress,
    string UserAgent);

public static class KeycloakLoginEventMapper
{
    public const int MaxEmailLength = 256;
    public const int MaxIpAddressLength = 64;
    public const int MaxEventIdLength = 128;

    public static readonly string[] TrackedEventTypes = ["LOGIN", "LOGIN_ERROR"];

    public static MappedKeycloakLoginEvent? Map(KeycloakAdminEvent ev)
    {
        if (!string.Equals(ev.Type, "LOGIN_ERROR", StringComparison.Ordinal))
            return null;

        var rawUsername = ev.Details is not null && ev.Details.TryGetValue("username", out var detailUsername)
            ? detailUsername?.Trim() ?? string.Empty
            : string.Empty;
        var username = Truncate(rawUsername, MaxEmailLength);

        var isCredentialError = string.Equals(ev.Error, "user_not_found", StringComparison.Ordinal)
            || string.Equals(ev.Error, "invalid_user_credentials", StringComparison.Ordinal)
            || string.Equals(ev.Error, "missing_username", StringComparison.Ordinal);

        string? result;
        if (string.Equals(ev.Error, "user_temporarily_disabled", StringComparison.Ordinal))
        {
            result = LoginResults.AccountDisabled;
        }
        else if (string.IsNullOrWhiteSpace(username))
        {
            if (!isCredentialError)
                return null;
            result = !string.IsNullOrWhiteSpace(ev.UserId)
                && string.Equals(ev.Error, "invalid_user_credentials", StringComparison.Ordinal)
                ? LoginResults.InvalidCredentials
                : LoginResults.FailedEmptyField;
        }
        else if (isCredentialError)
        {
            result = LoginResults.InvalidCredentials;
        }
        else if (string.Equals(ev.Error, "user_disabled", StringComparison.Ordinal))
        {
            result = LoginResults.AccountDisabled;
        }
        else
        {
            return null;
        }

        var rawEventId = !string.IsNullOrWhiteSpace(ev.Id)
            ? ev.Id.Trim()
            : $"{ev.Time}:{ev.Type}:{ev.ClientId}:{ev.UserId}:{rawUsername}:{ev.Error}";
        var eventId = rawEventId.Length <= MaxEventIdLength
            ? rawEventId
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawEventId)));
        var ipAddress = string.IsNullOrWhiteSpace(ev.IpAddress)
            ? "unknown"
            : Truncate(ev.IpAddress.Trim(), MaxIpAddressLength);

        return new MappedKeycloakLoginEvent(
            eventId,
            username,
            LoginPlatforms.WebApp,
            AuthenticationMethods.ExternalCredentials,
            result,
            DateTimeOffset.FromUnixTimeMilliseconds(ev.Time),
            ipAddress,
            LoginUserAgents.KeycloakEvent);
    }

    internal static string NormalizeEmail(string? email) => Truncate(email?.Trim() ?? string.Empty, MaxEmailLength);

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}

public static class SyncKeycloakLoginEventsHandler
{
    public const long LookbackWindowMs = 30_000;

    public static async Task Handle(
        SyncKeycloakLoginEvents command,
        IServiceScopeFactory scopeFactory,
        IOptions<KeycloakEventsOptions> options,
        IOptions<LoginHistoryRetentionOptions> retentionOptions,
        IUtcClock clock,
        IMessageContext messages,
        ILogger<SyncKeycloakLoginEvents> logger,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var interval = settings.Interval > TimeSpan.Zero ? settings.Interval : TimeSpan.FromMinutes(1);
        var retention = retentionOptions.Value.Retention > TimeSpan.Zero
            ? retentionOptions.Value.Retention
            : TimeSpan.FromDays(90);

        if (settings.IsConfigured)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var keycloakEvents = scope.ServiceProvider.GetRequiredService<IKeycloakEventsClient>();
                var db = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
                var loginRecords = scope.ServiceProvider.GetRequiredService<ILoginRecordWriter>();
                var userLookup = scope.ServiceProvider.GetRequiredService<ILoginEventUserLookup>();
                var lockouts = new KeycloakLockoutAudit(db,
                    scope.ServiceProvider.GetRequiredService<IDbContextOutbox>(), settings.LockoutDuration);

                var cursor = await db.KeycloakEventCursors
                    .SingleOrDefaultAsync(c => c.ClientId == settings.TargetClientId, cancellationToken);
                var sinceTimeMs = cursor?.LastEventTimeMs ?? 0;
                var replaySinceTimeMs = Math.Max(0, sinceTimeMs - LookbackWindowMs);
                var querySinceTimeMs = Math.Max(0, replaySinceTimeMs - (long)KeycloakLockoutAudit.FailureHistoryWindow.TotalMilliseconds);
                var retentionCutoffUtc = clock.UtcNow - retention;

                var events = await keycloakEvents.GetEventsAsync(
                    null,
                    KeycloakLoginEventMapper.TrackedEventTypes,
                    querySinceTimeMs,
                    cancellationToken);
                var recentUsers = events.Where(ev => ev.ClientId == settings.TargetClientId
                        && ev.Time >= replaySinceTimeMs && IsCountedFailure(ev))
                    .Select(ev => ev.UserId!).ToHashSet(StringComparer.Ordinal);
                var userMatches = new Dictionary<string, LoginEventUserMatch>(StringComparer.Ordinal);
                var keycloakUsers = new Dictionary<string, KeycloakEventUser?>(StringComparer.Ordinal);

                long maxTimeMs = sinceTimeMs;
                foreach (var ev in events)
                {
                    if (ev.Type != "LOGIN" && ev.ClientId != settings.TargetClientId)
                        continue;

                    if (ev.Time > maxTimeMs)
                        maxTimeMs = ev.Time;

                    if (ev.Type == "LOGIN")
                    {
                        lockouts.Reset(ev.UserId, DateTimeOffset.FromUnixTimeMilliseconds(ev.Time));
                        continue;
                    }

                    var mapped = KeycloakLoginEventMapper.Map(ev);
                    if (mapped is null)
                    {
                        logger.LogDebug(
                            "Ignoring unmapped Keycloak event {EventId} of type {EventType} with error {Error}.",
                            ev.Id, ev.Type, ev.Error);
                        continue;
                    }

                    if (mapped.OccurredAtUtc < retentionCutoffUtc)
                    {
                        logger.LogDebug(
                            "Skipping expired Keycloak event {EventId} occurred at {OccurredAtUtc:O} before retention cutoff {CutoffUtc:O}.",
                            mapped.EventId, mapped.OccurredAtUtc, retentionCutoffUtc);
                        continue;
                    }

                    var countsForLockout = IsCountedFailure(ev) && recentUsers.Contains(ev.UserId!);
                    if (ev.Time < replaySinceTimeMs && !countsForLockout)
                        continue;

                    LoginEventUserMatch? userMatch = null;
                    if (ev.UserId is null || !userMatches.TryGetValue(ev.UserId, out userMatch))
                    {
                        userMatch = await userLookup.FindAsync(ev.UserId, mapped.Email, cancellationToken);
                    }

                    var email = mapped.Email.Length == 0
                        ? KeycloakLoginEventMapper.NormalizeEmail(userMatch?.Email)
                        : mapped.Email;
                    if (email.Length == 0 && ev.UserId is string userId && !string.IsNullOrWhiteSpace(userId)
                        && mapped.Result == LoginResults.InvalidCredentials)
                    {
                        var keycloakUser = await FindKeycloakUserAsync(userId);
                        email = KeycloakLoginEventMapper.NormalizeEmail(keycloakUser?.Email);
                        if (userMatch is null && email.Length > 0)
                            userMatch = await userLookup.FindAsync(userId, email, cancellationToken);
                    }

                    if (ev.UserId is not null && userMatch is not null)
                        userMatches.TryAdd(ev.UserId, userMatch);

                    var entry = new LoginRecordEntry(
                        SessionId: null,
                        ClientId: settings.TargetClientId,
                        UserId: userMatch?.UserId,
                        Email: email,
                        Roles: [],
                        Platform: mapped.Platform,
                        AuthenticationMethod: mapped.AuthenticationMethod,
                        Company: userMatch?.Company ?? string.Empty,
                        OccurredAtUtc: mapped.OccurredAtUtc,
                        IpAddress: mapped.IpAddress,
                        Result: mapped.Result,
                        UserAgent: mapped.UserAgent,
                        KeycloakEventId: mapped.EventId);

                    if (ev.Time >= replaySinceTimeMs)
                        await loginRecords.RecordAsync(entry, cancellationToken);

                    if (countsForLockout)
                        await lockouts.TrackFailureAsync(ev.UserId!, entry, ev.Time >= replaySinceTimeMs, cancellationToken);
                }

                var passwordEvents = await keycloakEvents.GetEventsAsync(settings.TargetClientId,
                    KeycloakPasswordChange.TrackedEventTypes, replaySinceTimeMs, cancellationToken);
                var failedPasswordSync = false;
                foreach (var ev in passwordEvents)
                {
                    var change = KeycloakPasswordChange.Map(ev, settings.TargetClientId);
                    if (change is null)
                        continue;

                    try
                    {
                        await using var passwordScope = scopeFactory.CreateAsyncScope();
                        if (!await change.RecordAsync(passwordScope.ServiceProvider, userLookup, FindKeycloakUserAsync,
                            logger, cancellationToken))
                            failedPasswordSync = true;
                        maxTimeMs = Math.Max(maxTimeMs, ev.Time);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        failedPasswordSync = true;
                        logger.LogError("Failed to sync Keycloak password change {CorrelationId}: {FailureType}.",
                            change.CorrelationId, exception.GetType().Name);
                    }
                }

                if (!failedPasswordSync && (events.Count > 0 || passwordEvents.Count > 0))
                {
                    var nowUtc = clock.UtcNow;
                    if (cursor is null)
                    {
                        db.KeycloakEventCursors.Add(new KeycloakEventCursor(settings.TargetClientId, maxTimeMs, nowUtc));
                    }
                    else
                    {
                        cursor.Advance(maxTimeMs, nowUtc);
                    }
                    await db.SaveChangesAsync(cancellationToken);
                }

                async Task<KeycloakEventUser?> FindKeycloakUserAsync(string userId)
                {
                    if (!keycloakUsers.TryGetValue(userId, out var user))
                    {
                        user = await keycloakEvents.GetUserAsync(userId, cancellationToken);
                        keycloakUsers.Add(userId, user);
                    }
                    return user;
                }
            }
            catch (Exception exception)
            {
                logger.LogError(exception,
                    "Failed to sync Keycloak login events for client {ClientId}. Cursor was not advanced.",
                    settings.TargetClientId);
            }
        }

        if (command.ScheduleNext)
            await messages.ScheduleAsync(new SyncKeycloakLoginEvents(ScheduleNext: true), clock.UtcNow + interval);
    }

    private static bool IsCountedFailure(KeycloakAdminEvent ev) =>
        ev.Type == "LOGIN_ERROR" && ev.Error == "invalid_user_credentials" && !string.IsNullOrWhiteSpace(ev.UserId);
}

public sealed class KeycloakEventsBootstrap(
    IServiceScopeFactory scopeFactory,
    IOptions<KeycloakEventsOptions> options,
    IUtcClock clock,
    ILogger<KeycloakEventsBootstrap> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!settings.IsConfigured || string.IsNullOrWhiteSpace(settings.MessagingConnectionString))
            return;

        if (await IsAlreadyScheduledAsync(settings.MessagingConnectionString, cancellationToken))
            return;

        var interval = settings.Interval > TimeSpan.Zero ? settings.Interval : TimeSpan.FromMinutes(1);
        var nextRunUtc = clock.UtcNow + interval;
        await using var scope = scopeFactory.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        await bus.ScheduleAsync(new SyncKeycloakLoginEvents(ScheduleNext: true), nextRunUtc);
        logger.LogInformation("Scheduled Keycloak login events sync every {Interval} (first run {NextRunUtc:O}).",
            interval, nextRunUtc);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static async Task<bool> IsAlreadyScheduledAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("""
            IF OBJECT_ID(N'messaging.wolverine_incoming_envelopes', N'U') IS NULL
                SELECT 0;
            ELSE
                SELECT COUNT(1) FROM [messaging].[wolverine_incoming_envelopes]
                WHERE [message_type] LIKE N'%SyncKeycloakLoginEvents%' AND [status] = N'Scheduled';
            """, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) > 0;
    }
}
