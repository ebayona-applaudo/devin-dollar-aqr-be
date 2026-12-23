using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using DotNet.Testcontainers.Volumes;
using Testcontainers.Keycloak;

namespace AccessQr.IntegrationTests;

/// <summary>Keycloak with both realm files of the repository, imported fresh for every test run.</summary>
public sealed partial class KeycloakFixture : IAsyncDisposable
{
    public const string BackofficeClient = "accessqr-backoffice";
    public const string WebAppClient = "accessqr-webapp";
    private const string RedirectUri = "http://localhost:5173/";
    internal const string WebAppRedirectUri = "http://localhost:5174/";

    private readonly INetwork _network = new NetworkBuilder().Build();
    private readonly int _port = FreePort();
    private IContainer? _mailpit;
    private KeycloakContainer? _keycloak;

    public string MicrosoftUserPassword { get; } = NewPassword();
    public string TenantAdminPassword { get; } = NewPassword();
    public string ExtHostPassword { get; } = NewPassword();
    public string TenantAdminOtpSecret { get; } = RandomNumberGenerator.GetHexString(20);
    public string ExtHostOtpSecret { get; } = RandomNumberGenerator.GetHexString(20);
    public string BackendClientSecret { get; } = RandomNumberGenerator.GetHexString(32);
    public Uri BaseUrl => new($"http://localhost:{_port}");
    public string Authority => $"{BaseUrl}realms/accessqr";
    public string MailpitHost => _mailpit!.Hostname;
    public int MailpitSmtpPort => _mailpit!.GetMappedPublicPort(1025);
    public Uri MailpitUrl => new UriBuilder("http", MailpitHost, _mailpit!.GetMappedPublicPort(8025)).Uri;
    internal IContainer Mailpit => _mailpit!;

    public async Task StartAsync()
    {
        await _network.CreateAsync();
        _mailpit = new ContainerBuilder("axllent/mailpit:v1.27")
            .WithNetwork(_network)
            .WithNetworkAliases("mailpit")
            .WithPortBinding(FreePort(), 1025)
            .WithPortBinding(FreePort(), 8025)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(request =>
                request.ForPath("/readyz").ForPort(8025)))
            .Build();
        await _mailpit.StartAsync();

        Directory.CreateDirectory(Path.GetDirectoryName(MappersJar)!);
        File.Delete(MappersJar);
        ZipFile.CreateFromDirectory(Path.Combine(KeycloakRoot, "providers", "accessqr-mappers"), MappersJar);

        _keycloak = BuildKeycloak(_port, data: null);
        await _keycloak.StartAsync();
    }

    /// <summary>Starts another Keycloak that keeps its data in <paramref name="data"/>, as a persisted local Keycloak does.</summary>
    public async Task<KeycloakContainer> StartWithDataAsync(IVolume data)
    {
        var keycloak = BuildKeycloak(port: null, data);
        await keycloak.StartAsync();
        return keycloak;
    }

    private static string KeycloakRoot => Path.Combine(BackendFixtures.RepositoryRoot(), "keycloak");

    private static string MappersJar => Path.Combine(AppContext.BaseDirectory, "keycloak", "accessqr-mappers.jar");

    private KeycloakContainer BuildKeycloak(int? port, IVolume? data)
    {
        var builder = new KeycloakBuilder("quay.io/keycloak/keycloak:26.6")
            .WithCommand("--import-realm", "--features=scripts")
            // The default strategy also waits for the bootstrap admin to be created, which a persisted Keycloak never logs again.
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(request =>
                request.ForPath("/health/ready").ForPort(KeycloakBuilder.KeycloakHealthPort)))
            .WithNetwork(_network)
            .WithResourceMapping(new DirectoryInfo(Path.Combine(KeycloakRoot, "realms")), "/opt/keycloak/data/import/")
            .WithResourceMapping(new FileInfo(Path.Combine(KeycloakRoot, "banned-words.txt")),
                "/opt/keycloak/data/password-blacklists/")
            .WithResourceMapping(new FileInfo(MappersJar), "/opt/keycloak/providers/")
            .WithEnvironment("ACCESSQR_SMTP_HOST", "mailpit")
            .WithEnvironment("ACCESSQR_SMTP_PORT", "1025")
            .WithEnvironment("ACCESSQR_SSO_SESSION_IDLE_SECONDS", "1800")
            .WithEnvironment("ACCESSQR_BACKOFFICE_URL", RedirectUri.TrimEnd('/'))
            .WithEnvironment("ACCESSQR_WEBAPP_URL", "http://localhost:5174")
            .WithEnvironment("ACCESSQR_PASSWORD_RESET_API_URL", "http://localhost:5100")
            .WithEnvironment("ACCESSQR_MICROSOFT_BROWSER_URL", BaseUrl.ToString().TrimEnd('/'))
            .WithEnvironment("ACCESSQR_MICROSOFT_BACKCHANNEL_URL", "http://localhost:8080")
            .WithEnvironment("ACCESSQR_MICROSOFT_CLIENT_SECRET", RandomNumberGenerator.GetHexString(32))
            .WithEnvironment("ACCESSQR_BACKEND_CLIENT_SECRET", BackendClientSecret)
            .WithEnvironment("ACCESSQR_MICROSOFT_USER_PASSWORD", MicrosoftUserPassword)
            .WithEnvironment("ACCESSQR_TENANT_ADMIN_PASSWORD", TenantAdminPassword)
            .WithEnvironment("ACCESSQR_EXT_HOST_PASSWORD", ExtHostPassword)
            .WithEnvironment("ACCESSQR_TENANT_ADMIN_OTP_SECRET_DATA", OtpSecretData(TenantAdminOtpSecret))
            .WithEnvironment("ACCESSQR_EXT_HOST_OTP_SECRET_DATA", OtpSecretData(ExtHostOtpSecret));
        if (port is not null)
            builder = builder.WithPortBinding(port.Value, 8080);
        if (data is not null)
            builder = builder.WithVolumeMount(data, "/opt/keycloak/data");
        return builder.Build();
    }

    public async ValueTask DisposeAsync()
    {
        if (_keycloak is not null)
            await _keycloak.DisposeAsync();
        if (_mailpit is not null)
            await _mailpit.DisposeAsync();
        await _network.DisposeAsync();
    }

    public async Task<HttpClient> CreateAdminClientAsync(Uri? baseUrl = null)
    {
        baseUrl ??= BaseUrl;
        using var http = new HttpClient();
        using var response = await http.PostAsync(new Uri(baseUrl, "realms/master/protocol/openid-connect/token"),
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = "admin-cli",
                ["username"] = KeycloakBuilder.DefaultUsername,
                ["password"] = KeycloakBuilder.DefaultPassword
            }));
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString();
        var admin = new HttpClient { BaseAddress = new Uri(baseUrl, "admin/realms/") };
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return admin;
    }

    /// <summary>Signs a Dollarcity employee in through the "Microsoft" identity provider.</summary>
    public Task<SignInAttempt> SignInEmployeeAsync(string email, string? password = null, string clientId = BackofficeClient) =>
        SignInAsync(email, password ?? MicrosoftUserPassword, otpSecret: null, idpHint: "microsoft", clientId: clientId);

    public async Task<SignInAttempt> SignInAsync(string email, string password, string? otpSecret,
        string? idpHint = null, string clientId = BackofficeClient)
    {
        using var browser = new KeycloakBrowser();
        return await SignInAsync(browser, email, password, otpSecret, idpHint, clientId);
    }

    internal async Task<(SignInAttempt Attempt, string Secret)> EnrollWebAppOtpAsync(string email, string password)
    {
        using var browser = new KeycloakBrowser();
        string? secret = null;
        var attempt = await SignInAsync(browser, email, password, otpSecret: null, clientId: WebAppClient,
            handleChallenge: step =>
            {
                secret = KeycloakBrowser.ReadOtpSetupSecret(step.Page);
                return new() { ["totpSecret"] = secret, ["totp"] = Totp(secret, stepOffset: -1), ["userLabel"] = "Mi teléfono" };
            });
        return (attempt, secret ?? throw new InvalidOperationException("Sign-in did not require OTP setup."));
    }

    internal async Task<SignInAttempt> SignInWithWrongWebAppOtpAsync(string email, string password)
    {
        using var browser = new KeycloakBrowser();
        return await SignInAsync(browser, email, password, otpSecret: null, clientId: WebAppClient,
            handleChallenge: step =>
            {
                if (!step.Page.Contains("name=\"otp\"", StringComparison.Ordinal))
                    throw new InvalidOperationException("Sign-in did not reach the OTP prompt.");
                return new() { ["otp"] = "invalid" };
            });
    }

    internal async Task<SignInAttempt> SignInAsync(KeycloakBrowser browser, string email, string password,
        string? otpSecret, string? idpHint = null, string clientId = BackofficeClient,
        Func<BrowserStep, Dictionary<string, string>>? handleChallenge = null,
        Func<BrowserStep, Task<BrowserStep>>? handleRequiredAction = null)
    {
        var redirectUri = string.Equals(clientId, WebAppClient, StringComparison.Ordinal)
            ? WebAppRedirectUri
            : RedirectUri;
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var authorize = CreateAuthorizationUri(clientId, redirectUri, verifier, idpHint);
        var step = await browser.FollowAsync(HttpMethod.Get, authorize, null, redirectUri);
        step = await browser.SubmitAsync(step, new() { ["username"] = email, ["password"] = password }, redirectUri);
        if (step.Code is null && handleChallenge is not null)
            step = await browser.SubmitAsync(step, handleChallenge(step), redirectUri);
        else if (step.Code is null && otpSecret is not null && step.Page.Contains("name=\"otp\"", StringComparison.Ordinal))
            step = await browser.SubmitAsync(step, new() { ["otp"] = Totp(otpSecret) }, redirectUri);
        if (step.Code is null && handleRequiredAction is not null)
            step = await handleRequiredAction(step);
        if (step.Code is null)
            return new SignInAttempt(null, step.Page);

        return await ExchangeCodeAsync(step.Code, clientId, redirectUri, verifier);
    }

    internal async Task<BrowserStep> ResetWebAppPasswordAsync(
        KeycloakBrowser browser, string email, string password)
    {
        var authorize = CreateAuthorizationUri(WebAppClient, WebAppRedirectUri,
            Base64Url(RandomNumberGenerator.GetBytes(32)));
        var login = await browser.FollowAsync(HttpMethod.Get, authorize, null, WebAppRedirectUri);
        var resetForm = await browser.FollowAsync(HttpMethod.Get,
            KeycloakBrowser.FindLink(login, "/login-actions/reset-credentials"), null, WebAppRedirectUri);
        await browser.SubmitAsync(resetForm, new() { ["username"] = email }, WebAppRedirectUri);

        using var mail = new HttpClient { BaseAddress = MailpitUrl };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var search = $"/api/v1/search?query=to:{Uri.EscapeDataString(email)}";
        string messageId;
        while (true)
        {
            var result = await mail.GetFromJsonAsync<JsonElement>(search, timeout.Token);
            if (result.GetProperty("messages").ValueKind == JsonValueKind.Array &&
                result.GetProperty("messages").GetArrayLength() > 0)
            {
                messageId = result.GetProperty("messages")[0].GetProperty("ID").GetString()!;
                break;
            }
            await Task.Delay(100, timeout.Token);
        }

        var message = await mail.GetFromJsonAsync<JsonElement>($"/api/v1/message/{messageId}", timeout.Token);
        var emailPage = new BrowserStep(BaseUrl, message.GetProperty("HTML").GetString()!, null);
        var passwordForm = await browser.FollowAsync(HttpMethod.Get,
            KeycloakBrowser.FindLink(emailPage, "/login-actions/action-token"), null, WebAppRedirectUri);
        return await browser.SubmitAsync(passwordForm,
            new() { ["password-new"] = password, ["password-confirm"] = password }, WebAppRedirectUri);
    }

    private Uri CreateAuthorizationUri(string clientId, string redirectUri, string verifier, string? idpHint = null)
    {
        var query = new Dictionary<string, string?>
        {
            ["client_id"] = clientId,
            ["response_type"] = "code",
            ["scope"] = "openid",
            ["redirect_uri"] = redirectUri,
            ["code_challenge"] = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
            ["code_challenge_method"] = "S256",
            ["state"] = Guid.NewGuid().ToString("N"),
            ["kc_idp_hint"] = idpHint
        };
        return new Uri(BaseUrl, "realms/accessqr/protocol/openid-connect/auth?" + string.Join("&",
            query.Where(pair => pair.Value is not null)
                .Select(pair => $"{pair.Key}={Uri.EscapeDataString(pair.Value!)}")));
    }

    private async Task<SignInAttempt> ExchangeCodeAsync(string code, string clientId, string redirectUri, string verifier)
    {
        using var http = new HttpClient();
        using var response = await http.PostAsync(new Uri(BaseUrl, "realms/accessqr/protocol/openid-connect/token"),
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = clientId,
                ["code"] = code,
                ["redirect_uri"] = redirectUri,
                ["code_verifier"] = verifier
            }));
        response.EnsureSuccessStatusCode();
        var tokens = await response.Content.ReadFromJsonAsync<JsonElement>();
        return new SignInAttempt(tokens.GetProperty("access_token").GetString(), string.Empty)
        {
            IdToken = tokens.GetProperty("id_token").GetString(),
            RefreshToken = tokens.GetProperty("refresh_token").GetString()
        };
    }

    public static JsonElement Claims(string accessToken)
    {
        var payload = accessToken.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        return JsonDocument.Parse(Convert.FromBase64String(payload)).RootElement.Clone();
    }

    public static string Totp(string secret, int stepOffset = 0)
    {
        Span<byte> counter = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counter, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30 + stepOffset);
        var hash = HMACSHA1.HashData(Encoding.UTF8.GetBytes(secret), counter);
        var offset = hash[^1] & 0x0f;
        var value = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(offset)) & 0x7fffffff;
        return (value % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static string NewPassword() => $"Aq{RandomNumberGenerator.GetHexString(12, lowercase: true)}7!";

    private static string OtpSecretData(string secret) => $$"""{\"value\":\"{{secret}}\"}""";

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

public sealed record SignInAttempt(string? AccessToken, string Page)
{
    internal string? IdToken { get; init; }
    internal string? RefreshToken { get; init; }
    public string Token => AccessToken ?? throw new InvalidOperationException($"Sign-in ended without tokens: {Page}");
}

internal sealed record BrowserStep(Uri Url, string Page, string? Code);

/// <summary>A minimal browser: follows redirects and keeps cookies per path, as Keycloak's pages need.</summary>
internal sealed partial class KeycloakBrowser : IDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
    private readonly Dictionary<(string Name, string Path), string> _cookies = [];

    public void Dispose() => _http.Dispose();

    public static string ReadOtpSetupSecret(string page)
    {
        var secret = OtpSetupSecret().Match(page);
        return secret.Success ? WebUtility.HtmlDecode(secret.Groups[1].Value)
            : throw new InvalidOperationException("Sign-in did not reach the OTP setup prompt.");
    }

    public static Uri FindLink(BrowserStep step, string path) =>
        LinkHref().Matches(step.Page)
            .Select(match => new Uri(step.Url, WebUtility.HtmlDecode(match.Groups[1].Value)))
            .First(link => link.AbsolutePath.EndsWith(path, StringComparison.Ordinal));

    public async Task<BrowserStep> FollowAsync(HttpMethod method, Uri url, Dictionary<string, string>? form,
        string redirectUri)
    {
        while (true)
        {
            using var response = await SendAsync(method, url, form);
            if (response.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.MovedPermanently))
                return new BrowserStep(url, await response.Content.ReadAsStringAsync(), null);

            var location = new Uri(url, response.Headers.Location!);
            if (location.ToString().StartsWith(redirectUri, StringComparison.Ordinal))
            {
                var code = System.Web.HttpUtility.ParseQueryString(location.Query)["code"];
                return new BrowserStep(location, string.Empty, code);
            }

            (method, url, form) = (HttpMethod.Get, location, null);
        }
    }

    public Task<BrowserStep> SubmitAsync(BrowserStep step, Dictionary<string, string> fields, string redirectUri)
    {
        if (step.Code is not null)
            return Task.FromResult(step);
        var action = FormAction().Match(step.Page);
        if (!action.Success)
            return Task.FromResult(step);
        return FollowAsync(HttpMethod.Post, new Uri(step.Url, WebUtility.HtmlDecode(action.Groups[1].Value)), fields,
            redirectUri);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri url, Dictionary<string, string>? form)
    {
        using var request = new HttpRequestMessage(method, url);
        if (form is not null)
            request.Content = new FormUrlEncodedContent(form);
        var cookies = _cookies.Where(cookie => url.AbsolutePath.StartsWith(cookie.Key.Path, StringComparison.Ordinal))
            .Select(cookie => $"{cookie.Key.Name}={cookie.Value}")
            .ToList();
        if (cookies.Count > 0)
            request.Headers.Add("Cookie", string.Join("; ", cookies));

        var response = await _http.SendAsync(request);
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            foreach (var value in values)
                Store(value);
        }

        return response;
    }

    private void Store(string header)
    {
        var parts = header.Split(';', StringSplitOptions.TrimEntries);
        var separator = parts[0].IndexOf('=');
        var name = parts[0][..separator];
        var path = parts.Skip(1).FirstOrDefault(part => part.StartsWith("Path=", StringComparison.OrdinalIgnoreCase))?[5..] ?? "/";
        var expired = parts.Any(part => part.Equals("Max-Age=0", StringComparison.OrdinalIgnoreCase));
        if (expired)
            _cookies.Remove((name, path));
        else
            _cookies[(name, path)] = parts[0][(separator + 1)..];
    }

    [GeneratedRegex("<form[^>]*action=\"([^\"]+)\"")]
    private static partial Regex FormAction();

    [GeneratedRegex("<a\\b[^>]*href=[\"']([^\"']+)[\"']")]
    private static partial Regex LinkHref();

    [GeneratedRegex("name=\"totpSecret\" value=\"([^\"]+)\"")]
    private static partial Regex OtpSetupSecret();
}
