using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AccessQr.IdentityAccess.Domain;
using Microsoft.Extensions.Options;

namespace AccessQr.IdentityAccess.Commands;

public sealed class KeycloakAccountOptions
{
    public string Authority { get; set; } = "";
    public string BackendClientSecret { get; set; } = "";
}

public interface IKeycloakAccounts
{
    Task<string?> FindByEmailAsync(string email, CancellationToken ct);
    Task<string> CreateAsync(User user, CancellationToken ct);
    Task<bool> HasPasswordAsync(string id, CancellationToken ct);
    Task<bool> IsEnabledAsync(string id, CancellationToken ct);
    Task<string?> SetPasswordAsync(string id, string password, CancellationToken ct);
    Task SetEnabledAsync(string id, bool enabled, CancellationToken ct);
    Task<bool> ClearBruteForceAsync(string id, CancellationToken ct);
}

public sealed class KeycloakAccounts(IHttpClientFactory clients, IOptions<KeycloakAccountOptions> options,
    TimeProvider clock) : IKeycloakAccounts, IDisposable
{
    public const string ClientName = "keycloak-accounts";
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpiresAt;

    private Uri Authority => new(options.Value.Authority.TrimEnd('/') + "/", UriKind.Absolute);
    private Uri Admin => new(Authority, "../../admin/realms/" + Authority.Segments[^1]);

    public async Task<string?> FindByEmailAsync(string email, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"users?exact=true&email={Uri.EscapeDataString(email)}", null, ct);
        response.EnsureSuccessStatusCode();
        var users = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return users.EnumerateArray().SingleOrDefault() is { ValueKind: JsonValueKind.Object } user
            ? user.GetProperty("id").GetString() : null;
    }

    public async Task<string> CreateAsync(User user, CancellationToken ct)
    {
        var email = user.Email.ToLowerInvariant();
        using var response = await SendAsync(HttpMethod.Post, "users", new
        {
            username = email,
            email,
            firstName = user.GivenName,
            lastName = user.Surname,
            enabled = true,
            emailVerified = true,
            requiredActions = new[] { "CONFIGURE_TOTP" }
        }, ct);
        if (response.StatusCode != HttpStatusCode.Conflict)
            response.EnsureSuccessStatusCode();
        return await FindByEmailAsync(email, ct) ?? throw new InvalidOperationException("Keycloak account was not found.");
    }

    public async Task<bool> HasPasswordAsync(string id, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, UserPath(id, "credentials"), null, ct);
        response.EnsureSuccessStatusCode();
        var credentials = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return credentials.EnumerateArray().Any(item => item.GetProperty("type").GetString() == "password");
    }

    public async Task<bool> IsEnabledAsync(string id, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, UserPath(id), null, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        response.EnsureSuccessStatusCode();
        var user = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return user.GetProperty("enabled").GetBoolean();
    }

    public async Task<string?> SetPasswordAsync(string id, string password, CancellationToken ct)
    {
        // The realm uses a single regex for special characters and banned substrings. Disambiguate its error.
        if (password.Length < 10 || !password.Any(char.IsUpper) || !password.Any(char.IsDigit)
            || !password.Any(c => "¡!+?¿.$%&/()=@,".Contains(c)))
            return "PASSWORD_POLICY";

        using var response = await SendAsync(HttpMethod.Put, UserPath(id, "reset-password"),
            new { type = "password", value = password, temporary = false }, ct);
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            var refusal = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            var code = refusal.TryGetProperty("error", out var error) ? error.GetString() : null;
            var message = refusal.TryGetProperty("errorMessage", out var detail) ? detail.GetString() : null;
            return code switch
            {
                "invalidPasswordHistoryMessage" => "PASSWORD_REUSED",
                "invalidPasswordBlacklistedMessage" or "invalidPasswordRegexPatternMessage" => "PASSWORD_BANNED_WORD",
                _ when message == "Resetting to N old passwords is not allowed." => "PASSWORD_REUSED",
                _ => "PASSWORD_POLICY"
            };
        }
        response.EnsureSuccessStatusCode();
        return null;
    }

    public async Task SetEnabledAsync(string id, bool enabled, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Put, UserPath(id), new { enabled }, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task<bool> ClearBruteForceAsync(string id, CancellationToken ct)
    {
        var path = $"attack-detection/brute-force/users/{Uri.EscapeDataString(id)}";
        using var status = await SendAsync(HttpMethod.Get, path, null, ct);
        status.EnsureSuccessStatusCode();
        var state = await status.Content.ReadFromJsonAsync<JsonElement>(ct);
        using var cleared = await SendAsync(HttpMethod.Delete, path, null, ct);
        cleared.EnsureSuccessStatusCode();
        return state.TryGetProperty("disabled", out var disabled) && disabled.ValueKind == JsonValueKind.True;
    }

    private static string UserPath(string id, string? operation = null) =>
        "users/" + Uri.EscapeDataString(id) + (operation is null ? "" : "/" + operation);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? content, CancellationToken ct)
    {
        using var client = clients.CreateClient(ClientName);
        using var request = new HttpRequestMessage(method, new Uri(Admin, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await AccessTokenAsync(client, ct));
        if (content is not null)
            request.Content = JsonContent.Create(content);
        return await client.SendAsync(request, ct);
    }

    private async Task<string> AccessTokenAsync(HttpClient client, CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token is not null && clock.GetUtcNow() < _tokenExpiresAt)
                return _token;

            var now = clock.GetUtcNow();
            using var response = await client.PostAsync(new Uri(Authority, "protocol/openid-connect/token"),
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = "accessqr-backend",
                    ["client_secret"] = options.Value.BackendClientSecret
                }), ct);
            response.EnsureSuccessStatusCode();
            var data = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            _token = data.GetProperty("access_token").GetString()
                ?? throw new InvalidOperationException("Keycloak did not return an access token.");
            _tokenExpiresAt = now.AddSeconds(Math.Max(0, data.GetProperty("expires_in").GetInt32() - 10));
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    public void Dispose() => _tokenLock.Dispose();
}
