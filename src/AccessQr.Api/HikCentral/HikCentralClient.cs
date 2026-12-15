using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using AccessQr.Api.Configuration;
using AccessQr.Catalogs.Commands;
using AccessQr.SharedKernel.HikCentral;
using Microsoft.Extensions.Options;

namespace AccessQr.Api.HikCentral;

internal sealed class HikCentralClient(HttpClient http, IOptions<HikCentralOptions> options, TimeProvider clock,
    ILogger<HikCentralClient> logger, IOptions<HikCentralProfileSyncOptions>? profileSync = null) : IHikCentralClient
{
    internal const int MaximumResponseBytes = 4 * 1024 * 1024;
    private const string Json = "application/json";
    private const string ContentType = "application/json;charset=UTF-8";
    private const string UnexpectedCode = "HIKCENTRAL_UNEXPECTED_ERROR";

    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly Dictionary<string, HikCentralFailureKind> FailureKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["0x00052101"] = HikCentralFailureKind.Connection, ["0x00052102"] = HikCentralFailureKind.Connection,
        ["0x00052103"] = HikCentralFailureKind.Connection, ["0x00052104"] = HikCentralFailureKind.Connection,
        ["0x02401008"] = HikCentralFailureKind.Connection,
        ["4"] = HikCentralFailureKind.Connection, ["5"] = HikCentralFailureKind.Connection,
        ["6"] = HikCentralFailureKind.Connection, ["16"] = HikCentralFailureKind.Connection,
        ["194"] = HikCentralFailureKind.Connection,
        ["0x02401000"] = HikCentralFailureKind.Configuration, ["0x02401001"] = HikCentralFailureKind.Configuration,
        ["0x02401002"] = HikCentralFailureKind.Configuration, ["0x02401003"] = HikCentralFailureKind.Configuration,
        ["0x02401004"] = HikCentralFailureKind.Configuration, ["0x02401005"] = HikCentralFailureKind.Configuration,
        ["0x02401006"] = HikCentralFailureKind.Configuration, ["0x02401007"] = HikCentralFailureKind.Configuration,
        ["0x00072201"] = HikCentralFailureKind.Configuration, ["0x00072203"] = HikCentralFailureKind.Configuration,
        ["0x00072204"] = HikCentralFailureKind.Configuration,
        ["0x00052301"] = HikCentralFailureKind.Unexpected
    };

    private readonly HikCentralOptions _settings = options.Value;

    public Task<HikCentralResult<ReservationAdded>> AddReservationAsync(ReservationAddRequest request,
        bool retryConnectionFailures = false, CancellationToken cancellationToken = default) =>
        SendAsync<ReservationAdded>("/artemis/api/visitor/v2/appointment", request, retryConnectionFailures, cancellationToken,
            data => Present(data.AppointRecordId) && Present(data.VisitorId) && Present(data.AppointCode) && Present(data.QrCodeImage));

    public Task<HikCentralResult<string>> DeleteReservationAsync(ReservationDeleteRequest request,
        bool retryConnectionFailures = false, CancellationToken cancellationToken = default) =>
        SendAsync<string>("/artemis/api/visitor/v1/appointment/single/delete", request, retryConnectionFailures, cancellationToken);

    public Task<HikCentralResult<HikCentralPage<Reservation>>> ListReservationsAsync(ReservationListRequest request,
        bool retryConnectionFailures = false, CancellationToken cancellationToken = default) =>
        SendAsync<HikCentralPage<Reservation>>("/artemis/api/visitor/v1/appointment/appointmentlist", request,
            retryConnectionFailures, cancellationToken,
            page => page.List is not null && page.List.All(item => item is not null && Present(item.AppointId)));

    public Task<HikCentralResult<VisitorStatus>> GetVisitorStatusAsync(VisitorStatusRequest request,
        bool retryConnectionFailures = false, CancellationToken cancellationToken = default) =>
        SendAsync<VisitorStatus>("/artemis/api/visitor/v1/appointment/getVisitorStatus", request,
            retryConnectionFailures, cancellationToken, data => Present(data.Status));

    public Task<HikCentralResult<VisitorQr>> GetVisitorQrAsync(VisitorQrRequest request,
        bool retryConnectionFailures = false, CancellationToken cancellationToken = default) =>
        SendAsync<VisitorQr>("/artemis/api/visitor/v1/visitor/qr/get", request, retryConnectionFailures, cancellationToken,
            data => Present(data.QrCodeInfo?.QrCodeImage));

    public Task<HikCentralResult<HikCentralPage<AccessLevel>>> ListAccessLevelsAsync(AccessLevelListRequest request,
        bool retryConnectionFailures = false, CancellationToken cancellationToken = default) =>
        SendAsync<HikCentralPage<AccessLevel>>("/artemis/api/acs/v1/privilege/group", request,
            retryConnectionFailures, cancellationToken,
            page => page.List is not null && page.List.All(level => level is not null && Present(level.PrivilegeGroupId)),
            profileSync?.Value.MaxResponseBytes ?? HikCentralProfileSyncOptions.DefaultMaxResponseBytes);

    public Task<HikCentralResult<HikCentralVersion>> GetVersionAsync(
        bool retryConnectionFailures = false, CancellationToken cancellationToken = default) =>
        SendAsync<HikCentralVersion>("/artemis/api/common/v1/version", null, retryConnectionFailures, cancellationToken,
            data => Present(data.SoftVersion));

    private async Task<HikCentralResult<T>> SendAsync<T>(string path, object? body, bool retry, CancellationToken token,
        Func<T, bool>? isValid = null, int maxResponseBytes = MaximumResponseBytes)
    {
        var payload = body is null ? [] : JsonSerializer.SerializeToUtf8Bytes(body, WireJson);
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var result = await SendOnceAsync(path, payload, isValid, maxResponseBytes, token);
            if (result is not HikCentralResult<T>.Failure failure)
                return result;

            logger.LogWarning("HikCentral {Path} failed ({Kind}, {Code}): {Message}",
                path, failure.Kind, failure.HikCentralCode ?? failure.Code, failure.Message);

            if (!retry || failure.Kind != HikCentralFailureKind.Connection || attempt == _settings.RetryDelays.Length)
                return failure;

            await Task.Delay(_settings.RetryDelays[attempt], clock, token);
        }
    }

    private async Task<HikCentralResult<T>> SendOnceAsync<T>(string path, byte[] payload, Func<T, bool>? isValid,
        int maxResponseBytes, CancellationToken token)
    {
        if (_settings.BaseUrl is not { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0 } url
            || !Present(_settings.AppKey) || !Present(_settings.AppSecret))
            return new HikCentralResult<T>.Failure(HikCentralFailureKind.Configuration,
                "HIKCENTRAL_CONFIGURATION_ERROR", "An HTTPS base URL, AppKey and AppSecret are required.");

        using var timeout = new CancellationTokenSource(_settings.CallTimeout, clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        var artemisUri = new Uri(url, path);
        var requestUri = new UriBuilder(artemisUri) { Path = url.AbsolutePath.TrimEnd('/') + artemisUri.AbsolutePath }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
        {
            Content = new ByteArrayContent(payload)
        };
        request.Headers.Accept.ParseAdd(Json);
        request.Headers.ExpectContinue = false;
        request.Content.Headers.TryAddWithoutValidation("Content-Type", ContentType);
        string signature;
        try
        {
            if (Present(_settings.UserId))
                request.Headers.Add("userId", _settings.UserId);
            signature = ArtemisRequestSigner.Sign(request, artemisUri, _settings.AppKey, _settings.AppSecret, clock.GetUtcNow());
        }
        catch (FormatException)
        {
            return new HikCentralResult<T>.Failure(HikCentralFailureKind.Configuration,
                "HIKCENTRAL_CONFIGURATION_ERROR", "A HikCentral header setting is invalid.");
        }

        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode is >= HttpStatusCode.InternalServerError and <= (HttpStatusCode)599)
                return HttpFailure<T>(response.StatusCode, HikCentralFailureKind.Connection);
            if (!response.IsSuccessStatusCode)
                return HttpFailure<T>(response.StatusCode, HikCentralFailureKind.Unexpected);

            await response.Content.LoadIntoBufferAsync(maxResponseBytes, deadline.Token);
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: deadline.Token);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("code", out var codeValue))
                return InvalidResponse<T>(path, root);
            var code = codeValue.ValueKind switch
            {
                JsonValueKind.String => codeValue.GetString(),
                JsonValueKind.Number when codeValue.TryGetInt64(out var number) => number.ToString(CultureInfo.InvariantCulture),
                _ => null
            };
            if (string.IsNullOrWhiteSpace(code) || code.Length > 32)
                return InvalidResponse<T>(path, root);

            if (code != "0")
            {
                var message = root.TryGetProperty("msg", out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()!
                    : "HikCentral rejected the request.";
                var kind = FailureKinds.GetValueOrDefault(code, HikCentralFailureKind.Business);
                var safeCode = Redact(code, signature);
                return new HikCentralResult<T>.Failure(kind, kind == HikCentralFailureKind.Unexpected ? UnexpectedCode : safeCode,
                    Redact(message, signature), safeCode);
            }

            if (!root.TryGetProperty("data", out var data))
                return InvalidResponse<T>(path, root);
            var result = data.Deserialize<T>(WireJson);
            return result is not null && (isValid?.Invoke(result) ?? true)
                ? new HikCentralResult<T>.Success(result)
                : InvalidResponse<T>(path, root);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new HikCentralResult<T>.Failure(HikCentralFailureKind.Connection,
                "HIKCENTRAL_TIMEOUT", "The HikCentral call timed out.");
        }
        catch (HttpRequestException exception) when (exception.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            return InvalidResponse<T>(path, reason: "Response exceeded the configured byte limit.");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return new HikCentralResult<T>.Failure(HikCentralFailureKind.Connection,
                "HIKCENTRAL_CONNECTION_ERROR", "The connection to HikCentral failed.");
        }
        catch (JsonException)
        {
            return InvalidResponse<T>(path, reason: "Response did not contain valid JSON or did not match the expected schema.");
        }
    }

    private static HikCentralResult<T>.Failure HttpFailure<T>(HttpStatusCode status, HikCentralFailureKind kind) =>
        new(kind, $"HTTP_{(int)status}", $"HikCentral answered HTTP {(int)status}.");

    private HikCentralResult<T>.Failure InvalidResponse<T>(string path, JsonElement root = default,
        string reason = "Response did not match the expected schema.")
    {
        var data = Property(root, "data");
        var list = Property(data, "list");
        var payload = JsonSerializer.Serialize(new
        {
            root = root.ValueKind.ToString(),
            code = Property(root, "code").ValueKind.ToString(),
            data = data.ValueKind.ToString(),
            list = list.ValueKind.ToString(),
            count = list.ValueKind == JsonValueKind.Array ? list.GetArrayLength() : (int?)null,
            missingPrivilegeGroupIds = list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Count(row => Property(row, "privilegeGroupId") is var id &&
                    (id.ValueKind != JsonValueKind.String || !Present(id.GetString())))
                : (int?)null
        }, WireJson);
        logger.LogWarning("Invalid HikCentral payload at {Path}: {Reason} {Payload}", path, reason, payload);
        return new(HikCentralFailureKind.Unexpected, HikCentralFailureCodes.InvalidResponse, reason);
    }

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private string Redact(string value, string signature)
    {
        foreach (var secret in new[] { _settings.AppKey, _settings.AppSecret, _settings.UserId, signature }
            .Where(Present).OrderByDescending(secret => secret.Length))
            value = value.Replace(secret, "[REDACTED]", StringComparison.Ordinal);

        return value.Replace('\r', ' ').Replace('\n', ' ');
    }

    private static bool Present(string? value) => !string.IsNullOrWhiteSpace(value);
}
