using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using AccessQr.CorporateDirectory;
using AccessQr.CorporateDirectory.Graph;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class GraphCorporateDirectoryTests
{
    private const string TokenUrl = "https://login.microsoftonline.com/tenant-1/oauth2/v2.0/token";
    private const string ClientSecret = "client-secret-value";
    private const string AccessToken = "access-token-value";
    private const string Select = "id,displayName,givenName,surname,mail,userPrincipalName,department,accountEnabled";

    private static readonly object DisabledUser = new
    {
        id = "graph-1", displayName = "Andrés Díaz", givenName = "Andrés", surname = "Díaz",
        mail = "ad.disabled@dollarcity.com", userPrincipalName = "ad.disabled@dollarcity.com",
        department = "Operaciones de Edificios", accountEnabled = false
    };

    private readonly ConcurrentQueue<HttpRequestMessage> _requests = new();
    private readonly ConcurrentQueue<string> _tokenForms = new();
    private readonly LogCapture _logs = new();

    [Fact]
    public void Call_timeout_defaults_to_ten_seconds()
    {
        var configured = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json")).Build()
            .GetSection(DirectoryOptions.Section).Get<DirectoryOptions>()!;

        Assert.Equal(TimeSpan.FromSeconds(10), new DirectoryOptions().CallTimeout);
        Assert.Equal(TimeSpan.FromSeconds(10), configured.CallTimeout);
        Assert.Equal(DirectoryProvider.Graph, configured.Provider);
        Assert.Equal(new[] { "@dollarcity.com" }, configured.EmployeeDomains);
        Assert.Equal(new[] { "@dollarcity.com", "@camco.com.sv" }, configured.ApproverDomains);
    }

    [Fact]
    public async Task Search_sends_eventual_consistency_search_on_three_fields_and_maps_disabled_accounts()
    {
        using var directory = Create(_ => Users(DisabledUser));

        var found = Assert.IsType<DirectorySearchResult.Found>(await directory.SearchAsync("  andr\"és  "));

        var user = Assert.Single(found.Users);
        Assert.Equal(new DirectoryUser("graph-1", "Andrés Díaz", "Andrés", "Díaz", "ad.disabled@dollarcity.com",
            "ad.disabled@dollarcity.com", "Operaciones de Edificios", false), user);
        var request = Assert.Single(_requests, request => request.RequestUri!.Host == "graph.microsoft.com");
        Assert.Equal("/v1.0/users", request.RequestUri!.AbsolutePath);
        Assert.Equal("eventual", Assert.Single(request.Headers.GetValues("ConsistencyLevel")));
        Assert.Equal($"Bearer {AccessToken}", request.Headers.Authorization!.ToString());
        var query = Query(request);
        Assert.Equal("\"displayName:andr\\\"és\" OR \"mail:andr\\\"és\" OR \"userPrincipalName:andr\\\"és\"",
            query["$search"]);
        Assert.Equal(Select, query["$select"]);
        Assert.Equal("20", query["$top"]);
    }

    [Fact]
    public async Task Eligible_search_reads_past_an_ineligible_page_and_stops_at_the_result_limit()
    {
        const string next = "https://graph.microsoft.com/v1.0/users?$skiptoken=next";
        const string unused = "https://graph.microsoft.com/v1.0/users?$skiptoken=unused";
        var disabled = Enumerable.Range(1, 20).Select(number => User(number, false)).ToArray();
        var eligible = Enumerable.Range(21, 20).Select(number => User(number, true)).ToArray();
        using var directory = Create(request => request.RequestUri!.AbsoluteUri == next
            ? Json(new Dictionary<string, object> { ["value"] = eligible, ["@odata.nextLink"] = unused })
            : Json(new Dictionary<string, object> { ["value"] = disabled, ["@odata.nextLink"] = next }));

        var found = Assert.IsType<DirectorySearchResult.Found>(
            await directory.SearchAsync("employee", user => user.AccountEnabled));

        Assert.Equal(eligible, found.Users);
        Assert.Equal(2, _requests.Count(request => request.RequestUri!.Host == "graph.microsoft.com"));

        static DirectoryUser User(int number, bool enabled) => new(number.ToString(), $"Employee {number:D2}", null,
            null, null, $"employee{number}@dollarcity.com", null, enabled);
    }

    [Fact]
    public async Task Search_shorter_than_two_characters_sends_no_request()
    {
        using var directory = Create(_ => Users(DisabledUser));

        Assert.IsType<DirectorySearchResult.QueryTooShort>(await directory.SearchAsync(" a "));
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task Access_token_uses_client_credentials_and_is_cached_until_it_expires()
    {
        using var directory = Create(_ => Users(DisabledUser));

        await directory.SearchAsync("andrés");
        await directory.FindByEmailAsync("ad.disabled@dollarcity.com");

        var form = Assert.Single(_tokenForms);
        Assert.Contains("grant_type=client_credentials", form);
        Assert.Contains("client_id=client-1", form);
        Assert.Contains("scope=https%3A%2F%2Fgraph.microsoft.com%2F.default", form);
        Assert.Equal(2, _requests.Count(request => request.RequestUri!.Host == "graph.microsoft.com"));
    }

    [Fact]
    public async Task Lookup_filters_on_mail_or_user_principal_name_with_escaped_quotes()
    {
        using var directory = Create(_ => Users());

        Assert.IsType<DirectoryLookupResult.NotFound>(await directory.FindByEmailAsync(" o'brien@dollarcity.com "));

        var query = Query(Assert.Single(_requests, request => request.RequestUri!.Host == "graph.microsoft.com"));
        Assert.Equal("mail eq 'o''brien@dollarcity.com' or userPrincipalName eq 'o''brien@dollarcity.com'",
            query["$filter"]);
        Assert.Equal(Select, query["$select"]);
    }

    [Fact]
    public async Task Lookup_returns_the_user_with_its_status()
    {
        using var directory = Create(_ => Users(DisabledUser));

        var found = Assert.IsType<DirectoryLookupResult.Found>(
            await directory.FindByEmailAsync("AD.DISABLED@dollarcity.com"));

        Assert.False(found.User.AccountEnabled);
    }

    [Fact]
    public async Task Batch_lookup_filters_in_chunks_and_keys_users_by_requested_email()
    {
        var emails = Enumerable.Range(1, 12).Select(number => $"user{number}@dollarcity.com")
            .Append("AD.DISABLED@dollarcity.com").ToList();
        using var directory = Create(_ => Users(DisabledUser));

        var found = Assert.IsType<DirectoryBatchLookupResult.Found>(await directory.FindByEmailsAsync(emails));

        Assert.False(Assert.Single(found.UsersByEmail).Value.AccountEnabled);
        Assert.True(found.UsersByEmail.ContainsKey("ad.disabled@dollarcity.com"));
        var filters = _requests.Where(request => request.RequestUri!.Host == "graph.microsoft.com")
            .Select(request => Query(request)["$filter"]).ToList();
        Assert.Equal(2, filters.Count);
        Assert.StartsWith("mail in ('user1@dollarcity.com',", filters[0]);
        Assert.Contains(" or userPrincipalName in ('user1@dollarcity.com',", filters[0]);
    }

    [Fact]
    public async Task Batch_lookup_keeps_twenty_addresses_within_the_filter_expression_limit()
    {
        var emails = Enumerable.Range(1, 20).Select(number => $"user{number}@dollarcity.com").ToArray();
        using var directory = Create(_ => Users());

        Assert.IsType<DirectoryBatchLookupResult.Found>(await directory.FindByEmailsAsync(emails));

        var comparisons = _requests.Where(request => request.RequestUri!.Host == "graph.microsoft.com")
            .Select(request => Query(request)["$filter"].Count(character => character == '\'') / 2);
        Assert.Equal(new[] { 14, 14, 12 }, comparisons);
    }

    public static TheoryData<string> UnreachableFailures => ["users-503", "token-503", "refused"];

    [Theory]
    [MemberData(nameof(UnreachableFailures))]
    public async Task Server_errors_and_refused_connections_are_unreachable(string failure)
    {
        using var directory = Create(request => failure switch
        {
            "users-503" when request.RequestUri!.Host == "graph.microsoft.com" =>
                new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "token-503" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "refused" => throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused",
                new SocketException((int)SocketError.ConnectionRefused)),
            _ => Users(DisabledUser)
        }, tokenFromHandler: failure != "users-503");

        Assert.Equal(DirectoryUnavailableReason.Unreachable,
            Assert.IsType<DirectorySearchResult.Unavailable>(await directory.SearchAsync("andrés")).Reason);
        Assert.Equal(DirectoryUnavailableReason.Unreachable,
            Assert.IsType<DirectoryLookupResult.Unavailable>(
                await directory.FindByEmailAsync("ad.disabled@dollarcity.com")).Reason);
        Assert.Equal(DirectoryUnavailableReason.Unreachable,
            Assert.IsType<DirectoryBatchLookupResult.Unavailable>(
                await directory.FindByEmailsAsync(["ad.disabled@dollarcity.com"])).Reason);
    }

    [Fact]
    public async Task No_answer_within_the_call_timeout_is_a_timeout()
    {
        var never = new TaskCompletionSource<HttpResponseMessage>();
        using var directory = Create(_ => never.Task, TimeSpan.FromMilliseconds(200));

        Assert.Equal(DirectoryUnavailableReason.Timeout,
            Assert.IsType<DirectorySearchResult.Unavailable>(await directory.SearchAsync("andrés")).Reason);
        Assert.Equal(DirectoryUnavailableReason.Timeout,
            Assert.IsType<DirectoryLookupResult.Unavailable>(
                await directory.FindByEmailAsync("ad.disabled@dollarcity.com")).Reason);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_reported_as_a_timeout()
    {
        var never = new TaskCompletionSource<HttpResponseMessage>();
        using var directory = Create(_ => never.Task);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => directory.SearchAsync("andrés", cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task Rejected_credentials_fail_loudly_without_exposing_them()
    {
        using var directory = Create(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized), tokenFromHandler: true);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => directory.SearchAsync("andrés"));

        Assert.Contains("HTTP 401", error.Message);
        Assert.DoesNotContain(ClientSecret, error.Message);
    }

    [Fact]
    public async Task Logs_never_contain_the_client_secret_or_the_access_token()
    {
        var calls = 0;
        using var directory = Create(request => request.RequestUri!.Host == "graph.microsoft.com" &&
                                                Interlocked.Increment(ref calls) > 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Users(DisabledUser));

        await directory.SearchAsync("andrés");
        await directory.FindByEmailAsync("ad.disabled@dollarcity.com");

        Assert.NotEmpty(_logs.Entries);
        Assert.All(_logs.Entries, entry =>
        {
            Assert.DoesNotContain(ClientSecret, entry);
            Assert.DoesNotContain(AccessToken, entry);
        });
    }

    private GraphCorporateDirectory Create(Func<HttpRequestMessage, HttpResponseMessage> respond,
        bool tokenFromHandler = false) =>
        Create(request => Task.FromResult(respond(request)), tokenFromHandler: tokenFromHandler);

    private GraphCorporateDirectory Create(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond,
        TimeSpan? callTimeout = null, bool tokenFromHandler = false)
    {
        var handler = new StubHandler(async request =>
        {
            _requests.Enqueue(request);
            if (request.RequestUri!.ToString() == TokenUrl)
            {
                _tokenForms.Enqueue(await request.Content!.ReadAsStringAsync());
                if (!tokenFromHandler)
                    return Json(new { access_token = AccessToken, expires_in = 3599, token_type = "Bearer" });
            }

            return await respond(request);
        });
        var loggerFactory = LoggerFactory.Create(logging =>
            logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs));
        return new GraphCorporateDirectory(new HttpClient(handler),
            Options.Create(new DirectoryOptions { CallTimeout = callTimeout ?? TimeSpan.FromSeconds(10) }),
            Options.Create(new MicrosoftGraphOptions
            {
                TenantId = "tenant-1", ClientId = "client-1", ClientSecret = ClientSecret
            }),
            TimeProvider.System, loggerFactory.CreateLogger<GraphCorporateDirectory>());
    }

    private static HttpResponseMessage Users(params object[] users) => Json(new { value = users });

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(body)
    };

    private static Dictionary<string, string> Query(HttpRequestMessage request) =>
        request.RequestUri!.Query.TrimStart('?').Split('&').Select(pair => pair.Split('=', 2))
            .ToDictionary(pair => Uri.UnescapeDataString(pair[0]), pair => Uri.UnescapeDataString(pair[1]));

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            await respond(request).WaitAsync(cancellationToken);
    }

    private sealed class LogCapture : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue($"{formatter(state, exception)} {exception}");

        public void Dispose()
        {
        }
    }
}
