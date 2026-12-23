using System.Net;
using System.Net.Http.Json;
using AccessQr.Api.Configuration;
using AccessQr.Api.HikCentral;
using AccessQr.SharedKernel.HikCentral;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class HikCentralClientTests
{
    private const string Key = "test-app-key";
    private const string Secret = "test-app-secret";
    private const string UserId = "test-user-id";
    private const string VersionPath = "/artemis/api/common/v1/version";

    [Fact]
    public void Artemis_reference_canonical_string_matches_a_known_hmac_vector()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            "https://localhost/artemis/api/example?qb=B&x-body=x&a-body=a&qa=a") { Content = new ByteArrayContent([]) };
        request.Headers.Accept.ParseAdd("*/*");
        request.Content.Headers.TryAddWithoutValidation("Content-Type", "text/plain;charset=UTF-8");
        request.Headers.Add("Header-A", " A ");
        request.Headers.Add("Header-B", "b");
        request.Headers.Add("X-Ca-Key", "29666671");
        request.Headers.Add("X-Ca-Timestamp", "1479968678000");
        request.Headers.Add("X-Ca-Signature-Headers", "header-a,header-b,x-ca-key,x-ca-timestamp");

        var canonical = ArtemisRequestSigner.BuildStringToSign(request, request.RequestUri!);
        Assert.Equal("""
            POST
            */*
            text/plain;charset=UTF-8
            header-a:A
            header-b:b
            x-ca-key:29666671
            x-ca-timestamp:1479968678000
            /artemis/api/example?a-body=a&qa=a&qb=B&x-body=x
            """, canonical);
        Assert.Equal("969TwsVm4e1WsDnDDN09T21d/E66PCE7wNz/7AVhVQ0=",
            ArtemisRequestSigner.ComputeSignature(canonical, "known-test-secret"));
    }

    [Theory]
    [InlineData("https://host/gateway/")]
    [InlineData("https://host/gateway")]
    public async Task Routes_through_gateway_prefix_but_signs_the_Artemis_path(string baseUrl)
    {
        using var http = new HttpClient(new StubHandler(request =>
        {
            Assert.Equal("https://host/gateway" + VersionPath, request.RequestUri!.AbsoluteUri);
            var canonical = $"POST\napplication/json\napplication/json;charset=UTF-8\n"
                + $"x-ca-key:{Key}\nx-ca-nonce:{Header(request, "X-Ca-Nonce")}\n"
                + $"x-ca-timestamp:1479968678000\n{VersionPath}";
            Assert.Equal(ArtemisRequestSigner.ComputeSignature(canonical, Secret), Header(request, "X-Ca-Signature"));
            return Version();
        }));

        var result = await Client(http, baseUrl: baseUrl).GetVersionAsync();
        Assert.IsType<HikCentralResult<HikCentralVersion>.Success>(result);
    }

    [Theory]
    [InlineData("")]
    [InlineData(UserId)]
    public async Task Signs_version_request_and_accepts_numeric_success(string userId)
    {
        using var http = new HttpClient(new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(VersionPath, request.RequestUri!.AbsolutePath);
            Assert.Equal("https", request.RequestUri.Scheme);
            Assert.Equal("application/json", Header(request, "Accept"));
            Assert.Equal("application/json;charset=UTF-8", request.Content!.Headers.NonValidated["Content-Type"].ToString());
            Assert.False(request.Headers.ExpectContinue);
            if (userId.Length == 0)
                Assert.False(request.Headers.Contains("userId"));
            else
                Assert.Equal(userId, Header(request, "userId"));
            Assert.Equal("x-ca-key,x-ca-nonce,x-ca-timestamp", Header(request, "X-Ca-Signature-Headers"));
            Assert.Equal(Key, Header(request, "X-Ca-Key"));
            Assert.True(Guid.TryParse(Header(request, "X-Ca-Nonce"), out _));
            Assert.Equal("1479968678000", Header(request, "X-Ca-Timestamp"));
            Assert.Equal(ArtemisRequestSigner.ComputeSignature(ArtemisRequestSigner.BuildStringToSign(request, request.RequestUri), Secret),
                Header(request, "X-Ca-Signature"));
            return Version();
        }));

        var result = await Client(http, userId: userId).GetVersionAsync();
        Assert.Equal("V3.0.1", Assert.IsType<HikCentralResult<HikCentralVersion>.Success>(result).Data.SoftVersion);
    }

    [Theory]
    [InlineData("0x00052101", HikCentralFailureKind.Connection)]
    [InlineData("0x00052102", HikCentralFailureKind.Connection)]
    [InlineData("0x00052103", HikCentralFailureKind.Connection)]
    [InlineData("0x00052104", HikCentralFailureKind.Connection)]
    [InlineData("0x02401008", HikCentralFailureKind.Connection)]
    [InlineData("4", HikCentralFailureKind.Connection)]
    [InlineData("5", HikCentralFailureKind.Connection)]
    [InlineData("6", HikCentralFailureKind.Connection)]
    [InlineData("16", HikCentralFailureKind.Connection)]
    [InlineData("194", HikCentralFailureKind.Connection)]
    [InlineData("0x02401000", HikCentralFailureKind.Configuration)]
    [InlineData("0x02401001", HikCentralFailureKind.Configuration)]
    [InlineData("0x02401002", HikCentralFailureKind.Configuration)]
    [InlineData("0x02401003", HikCentralFailureKind.Configuration)]
    [InlineData("0x02401004", HikCentralFailureKind.Configuration)]
    [InlineData("0x02401005", HikCentralFailureKind.Configuration)]
    [InlineData("0x02401006", HikCentralFailureKind.Configuration)]
    [InlineData("0x02401007", HikCentralFailureKind.Configuration)]
    [InlineData("0x00072201", HikCentralFailureKind.Configuration)]
    [InlineData("0x00072203", HikCentralFailureKind.Configuration)]
    [InlineData("0x00072204", HikCentralFailureKind.Configuration)]
    [InlineData("0x00072002", HikCentralFailureKind.Business)]
    [InlineData("0x00052301", HikCentralFailureKind.Unexpected)]
    public async Task Classifies_vendor_codes_and_retries_only_connections(string code, HikCentralFailureKind kind)
    {
        using var handler = new StubHandler(_ => Response(new { code, msg = "Vendor message" }));
        using var http = new HttpClient(handler);
        var result = await Client(http, [TimeSpan.Zero]).GetVersionAsync(retryConnectionFailures: true);
        var failure = Assert.IsType<HikCentralResult<HikCentralVersion>.Failure>(result);
        Assert.Equal(kind, failure.Kind);
        Assert.Equal(code, failure.HikCentralCode);
        Assert.Equal(kind == HikCentralFailureKind.Unexpected ? "HIKCENTRAL_UNEXPECTED_ERROR" : code, failure.Code);
        Assert.Equal("Vendor message", failure.Message);
        Assert.Equal(kind == HikCentralFailureKind.Connection ? 2 : 1, handler.Calls);
    }

    [Fact]
    public async Task Retries_http_503_with_exact_default_delays_and_fresh_signatures()
    {
        var nonces = new HashSet<string>();
        using var handler = new StubHandler(request => nonces.Add(Header(request, "X-Ca-Nonce")) && nonces.Count == 4
            ? Version()
            : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var http = new HttpClient(handler);
        var clock = new RetryClock();
        var settings = new HikCentralOptions();
        settings.SetDefaultRetryDelays();

        var result = await Client(http, settings.RetryDelays, clock: clock).GetVersionAsync(retryConnectionFailures: true);

        Assert.IsType<HikCentralResult<HikCentralVersion>.Success>(result);
        Assert.Equal(4, handler.Calls);
        Assert.Equal(4, nonces.Count);
        Assert.Equal(new[] { 5, 15, 30 }.Select(seconds => TimeSpan.FromSeconds(seconds)), clock.Delays);
    }

    [Fact]
    public async Task Rejects_entire_page_when_one_access_level_lacks_an_id()
    {
        var logger = new CaptureLogger();
        using var handler = new StubHandler(_ => Response(new { code = "0", data = new
        {
            total = 2, pageNo = 1, pageSize = 2,
            list = new[] { new { privilegeGroupId = "1" }, new { privilegeGroupId = (string)null! } }
        } }));
        using var http = new HttpClient(handler);

        var result = await Client(http, [TimeSpan.Zero], logger: logger)
            .ListAccessLevelsAsync(new(1, 2, 2), retryConnectionFailures: true);
        var failure = Assert.IsType<HikCentralResult<HikCentralPage<AccessLevel>>.Failure>(result);
        Assert.Equal(HikCentralFailureKind.Unexpected, failure.Kind);
        Assert.Equal(HikCentralFailureCodes.InvalidResponse, failure.Code);
        Assert.Contains(logger.Messages, message => message.Contains("\"missingPrivilegeGroupIds\":1", StringComparison.Ordinal));
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("{")]
    [InlineData(null)]
    public async Task Rejects_malformed_or_oversized_body_without_retrying(string? body)
    {
        using var handler = new StubHandler(_ => new HttpResponseMessage
        {
            Content = new StringContent(body ?? new string(' ', HikCentralClient.MaximumResponseBytes + 1))
        });
        using var http = new HttpClient(handler);

        var result = await Client(http, [TimeSpan.Zero]).GetVersionAsync(retryConnectionFailures: true);
        var failure = Assert.IsType<HikCentralResult<HikCentralVersion>.Failure>(result);
        Assert.Equal(HikCentralFailureKind.Unexpected, failure.Kind);
        Assert.Equal(HikCentralFailureCodes.InvalidResponse, failure.Code);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Logs_code_message_and_path_without_credentials_or_signature()
    {
        var logger = new CaptureLogger();
        var signature = "";
        using var http = new HttpClient(new StubHandler(request =>
        {
            signature = Header(request, "X-Ca-Signature");
            return Response(new { code = "0x02401003", msg = $"Rejected: {Key} {Secret} {UserId} {signature}" });
        }));
        await Client(http, userId: UserId, logger: logger).GetVersionAsync();

        var log = Assert.Single(logger.Messages);
        Assert.Contains(VersionPath, log);
        Assert.Contains("0x02401003", log);
        Assert.Contains("Rejected:", log);
        foreach (var value in new[] { Key, Secret, UserId, signature })
            Assert.DoesNotContain(value, log);
    }

    private static HikCentralClient Client(HttpClient http, TimeSpan[]? delays = null, string userId = "",
        TimeProvider? clock = null, CaptureLogger? logger = null, string baseUrl = "https://localhost") =>
        new(http, Options.Create(new HikCentralOptions
        {
            BaseUrl = new Uri(baseUrl),
            AppKey = Key,
            AppSecret = Secret,
            UserId = userId,
            RetryDelays = delays ?? []
        }), clock ?? new RetryClock(), logger ?? new CaptureLogger());

    private static HttpResponseMessage Version() =>
        Response(new { code = 0, msg = "Success", data = new { produceName = "VMSPlatform", softVersion = "V3.0.1" } });

    private static HttpResponseMessage Response(object envelope) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(envelope) };

    private static string Header(HttpRequestMessage request, string name) => request.Headers.NonValidated[name].ToString();

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond(request));
        }
    }

    private sealed class RetryClock : TimeProvider
    {
        public List<TimeSpan> Delays { get; } = [];

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(1479968678000);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != TimeSpan.FromSeconds(60))
            {
                Delays.Add(dueTime);
                dueTime = TimeSpan.Zero;
            }
            return System.CreateTimer(callback, state, dueTime, period);
        }
    }

    private sealed class CaptureLogger : ILogger<HikCentralClient>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}
