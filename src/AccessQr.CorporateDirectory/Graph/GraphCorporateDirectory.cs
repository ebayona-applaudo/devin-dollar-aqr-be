using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AccessQr.CorporateDirectory.Graph;

/// <summary>Reads Microsoft Entra ID through Microsoft Graph with the application permission User.Read.All.</summary>
public sealed partial class GraphCorporateDirectory(
    HttpClient httpClient,
    IOptions<DirectoryOptions> directoryOptions,
    IOptions<MicrosoftGraphOptions> graphOptions,
    TimeProvider timeProvider,
    ILogger<GraphCorporateDirectory> logger) : ICorporateDirectory, IDisposable
{
    private const string UsersUrl = "https://graph.microsoft.com/v1.0/users";
    private const string Select = "id,displayName,givenName,surname,mail,userPrincipalName,department,accountEnabled";
    private const int BatchFilterExpressionLimit = 15;
    private const int EmailsPerRequest = BatchFilterExpressionLimit / 2;
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private AccessToken? _token;

    public async Task<DirectorySearchResult> SearchAsync(string query, Func<DirectoryUser, bool>? eligibility = null,
        CancellationToken cancellationToken = default)
    {
        if (!DirectorySearch.TryNormalize(query, out var text))
            return new DirectorySearchResult.QueryTooShort();

        var term = EscapeSearch(text);
        var search = $"\"displayName:{term}\" OR \"mail:{term}\" OR \"userPrincipalName:{term}\"";
        var url = $"{UsersUrl}?$search={Uri.EscapeDataString(search)}&$select={Select}" +
                  $"&$top={DirectorySearch.MaximumResults}&$orderby=displayName&$count=true";
        var matches = new List<DirectoryUser>();
        while (true)
        {
            var outcome = await GetUsersAsync(url, cancellationToken);
            if (outcome.Reason is { } reason)
                return new DirectorySearchResult.Unavailable(reason);
            matches.AddRange(eligibility is null ? outcome.Users : outcome.Users.Where(eligibility));
            if (eligibility is null || matches.Count >= DirectorySearch.MaximumResults || outcome.NextLink is null)
                return new DirectorySearchResult.Found(DirectorySearch.Order(matches));
            if (!Uri.TryCreate(outcome.NextLink, UriKind.Absolute, out var next) ||
                next.GetLeftPart(UriPartial.Authority) != "https://graph.microsoft.com")
                throw new InvalidOperationException("Microsoft Graph returned an invalid users continuation URL.");
            url = next.AbsoluteUri;
        }
    }

    public async Task<DirectoryLookupResult> FindByEmailAsync(string email, CancellationToken cancellationToken = default)
    {
        var address = email.Trim();
        var literal = EscapeFilter(address);
        var outcome = await GetUsersAsync(FilterUrl($"mail eq {literal} or userPrincipalName eq {literal}"),
            cancellationToken);
        if (outcome.Reason is { } reason)
            return new DirectoryLookupResult.Unavailable(reason);

        var user = outcome.Users.FirstOrDefault(candidate => candidate.HasEmail(address));
        return user is null ? new DirectoryLookupResult.NotFound() : new DirectoryLookupResult.Found(user);
    }

    public async Task<DirectoryBatchLookupResult> FindByEmailsAsync(IReadOnlyCollection<string> emails,
        CancellationToken cancellationToken = default)
    {
        var found = new Dictionary<string, DirectoryUser>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in emails.Select(email => email.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)
                     .Chunk(EmailsPerRequest))
        {
            var literals = string.Join(",", chunk.Select(EscapeFilter));
            var outcome = await GetUsersAsync(FilterUrl($"mail in ({literals}) or userPrincipalName in ({literals})"),
                cancellationToken);
            if (outcome.Reason is { } reason)
                return new DirectoryBatchLookupResult.Unavailable(reason);

            foreach (var email in chunk)
            {
                if (outcome.Users.FirstOrDefault(user => user.HasEmail(email)) is { } user)
                    found[email] = user;
            }
        }

        return new DirectoryBatchLookupResult.Found(found);
    }

    /// <summary>
    /// A client outside IHttpClientFactory: failures must surface as "directory unavailable" without the default
    /// resilience retries, and request logs would expose the tenant id. The call timeout is applied per call.
    /// </summary>
    public static HttpClient CreateHttpClient() =>
        new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

    public void Dispose()
    {
        httpClient.Dispose();
        _tokenLock.Dispose();
    }

    private static string FilterUrl(string filter) =>
        $"{UsersUrl}?$filter={Uri.EscapeDataString(filter)}&$select={Select}";

    private static string EscapeSearch(string text) => text.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static string EscapeFilter(string text) => $"'{text.Replace("'", "''")}'";

    private async Task<UsersOutcome> GetUsersAsync(string url, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(directoryOptions.Value.CallTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
                await GetAccessTokenAsync(timeout.Token));
            request.Headers.Add("ConsistencyLevel", "eventual");

            using var response = await httpClient.SendAsync(request, timeout.Token);
            EnsureSuccess(response, "users");
            var page = await response.Content.ReadFromJsonAsync<UsersPage>(Json, timeout.Token);
            return new UsersOutcome(page?.Value ?? [], null, page?.NextLink);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unavailable(DirectoryUnavailableReason.Timeout);
        }
        catch (HttpRequestException exception)
        {
            LogRequestFailed(exception.StatusCode is { } status ? (int)status : null, exception.HttpRequestError);
            return Unavailable(DirectoryUnavailableReason.Unreachable);
        }
    }

    private UsersOutcome Unavailable(DirectoryUnavailableReason reason)
    {
        LogUnavailable(reason);
        return new UsersOutcome([], reason);
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (_token is { } cached && cached.IsValidAt(timeProvider.GetUtcNow()))
            return cached.Value;

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (_token is { } current && current.IsValidAt(timeProvider.GetUtcNow()))
                return current.Value;

            var graph = graphOptions.Value;
            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"https://login.microsoftonline.com/{Uri.EscapeDataString(graph.TenantId)}/oauth2/v2.0/token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = graph.ClientId,
                    ["client_secret"] = graph.ClientSecret,
                    ["scope"] = "https://graph.microsoft.com/.default",
                    ["grant_type"] = "client_credentials"
                })
            };
            using var response = await httpClient.SendAsync(request, cancellationToken);
            EnsureSuccess(response, "token");
            var token = await response.Content.ReadFromJsonAsync<TokenResponse>(Json, cancellationToken);
            if (string.IsNullOrEmpty(token?.AccessToken))
                throw new InvalidOperationException("The Microsoft identity platform returned no access token.");

            _token = new AccessToken(token.AccessToken,
                timeProvider.GetUtcNow().AddSeconds(token.ExpiresIn) - TokenRefreshMargin);
            return token.AccessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response, string operation)
    {
        if (response.IsSuccessStatusCode)
            return;
        if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new HttpRequestException(HttpRequestError.Unknown, null, null, response.StatusCode);

        throw new InvalidOperationException(
            $"Microsoft Graph {operation} request failed with HTTP {(int)response.StatusCode}; " +
            "check the MicrosoftGraph settings and the User.Read.All permission.");
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Corporate directory unavailable: {Reason}.")]
    private partial void LogUnavailable(DirectoryUnavailableReason reason);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Corporate directory request failed (HTTP status {StatusCode}, error {Error}).")]
    private partial void LogRequestFailed(int? statusCode, HttpRequestError error);

    private sealed record AccessToken(string Value, DateTimeOffset RefreshAt)
    {
        public bool IsValidAt(DateTimeOffset now) => now < RefreshAt;
    }

    private sealed record UsersOutcome(IReadOnlyList<DirectoryUser> Users, DirectoryUnavailableReason? Reason,
        string? NextLink = null);

    private sealed record UsersPage(DirectoryUser[] Value, [property: JsonPropertyName("@odata.nextLink")] string? NextLink);

    private sealed record TokenResponse(
        [property: System.Text.Json.Serialization.JsonPropertyName("access_token")] string AccessToken,
        [property: System.Text.Json.Serialization.JsonPropertyName("expires_in")] int ExpiresIn);
}
