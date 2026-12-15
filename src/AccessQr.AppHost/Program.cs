using System.IO.Compression;
using AccessQr.AppHost;
using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(args);

var sql = builder.AddSqlServer("sql").WithImageTag("2022-latest");
var database = sql.AddDatabase("accessqr");
var storage = builder.AddAzureStorage("storage").RunAsEmulator();
var blobs = storage.AddBlobs("blobs");
storage.AddBlobContainer("visit-attachments", "visit-attachments");
storage.AddBlobContainer("qr-images", "qr-images");

var mailpit = builder.AddContainer("mailpit", "axllent/mailpit", "v1.27")
    .WithHttpEndpoint(targetPort: 8025, name: "web")
    .WithEndpoint(targetPort: 1025, name: "smtp")
    .WithHttpHealthCheck("/readyz", endpointName: "web");

var smtp = mailpit.GetEndpoint("smtp");
var backendRoot = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "../.."));
var keycloakRoot = Path.Combine(backendRoot, "keycloak");
const string keycloakBrowserUrl = "http://localhost:8080";
const string backofficeUrl = "http://localhost:5173";
const string webAppUrl = "http://localhost:5174";
// Feeds both the realm's SSO session idle and the web apps' browser idle timeout, so they stay equal.
var idleTimeoutSeconds = builder.AddParameter("idle-timeout-seconds",
    builder.Configuration["Parameters:idle-timeout-seconds"] ?? "1800");
var backendClientSecret = AddSecret("keycloak-backend-client-secret",
    new GenerateParameterDefault { MinLength = 32, Special = false });
var keycloak = builder.AddKeycloak("keycloak", new Uri(keycloakBrowserUrl).Port)
    .WithRealmImport(Path.Combine(keycloakRoot, "realms"))
    .WithEnabledFeatures("scripts")
    .WithBindMount(Path.Combine(keycloakRoot, "banned-words.txt"),
        "/opt/keycloak/data/password-blacklists/banned-words.txt", isReadOnly: true)
    .WithBindMount(CreateMapperProvider(), "/opt/keycloak/providers/accessqr-mappers.jar", isReadOnly: true)
    .WithEnvironment("ACCESSQR_SMTP_HOST", ReferenceExpression.Create($"{smtp.Property(EndpointProperty.Host)}"))
    .WithEnvironment("ACCESSQR_SMTP_PORT", ReferenceExpression.Create($"{smtp.Property(EndpointProperty.Port)}"))
    .WithEnvironment("ACCESSQR_SSO_SESSION_IDLE_SECONDS", idleTimeoutSeconds)
    .WithEnvironment("ACCESSQR_BACKOFFICE_URL", backofficeUrl)
    .WithEnvironment("ACCESSQR_WEBAPP_URL", webAppUrl)
    .WithEnvironment("ACCESSQR_MICROSOFT_BROWSER_URL", keycloakBrowserUrl)
    .WithEnvironment("ACCESSQR_MICROSOFT_BACKCHANNEL_URL", "http://localhost:8080")
    .WithEnvironment("ACCESSQR_MICROSOFT_CLIENT_SECRET", AddSecret("keycloak-microsoft-client-secret",
        new GenerateParameterDefault { MinLength = 32, Special = false }))
    .WithEnvironment("ACCESSQR_BACKEND_CLIENT_SECRET", backendClientSecret)
    .WithEnvironment("ACCESSQR_MICROSOFT_USER_PASSWORD", AddSecret("microsoft-user-password", new TestUserPasswordDefault()))
    .WithEnvironment("ACCESSQR_TENANT_ADMIN_PASSWORD", AddSecret("tenant-admin-password", new TestUserPasswordDefault()))
    .WithEnvironment("ACCESSQR_EXT_HOST_PASSWORD", AddSecret("ext-host-password", new TestUserPasswordDefault()))
    .WithEnvironment("ACCESSQR_TENANT_ADMIN_OTP_SECRET_DATA", OtpSecretData("tenant-admin-otp-secret"))
    .WithEnvironment("ACCESSQR_EXT_HOST_OTP_SECRET_DATA", OtpSecretData("ext-host-otp-secret"))
    .WaitFor(mailpit);
if (builder.Configuration.GetValue<bool>("Keycloak:PersistData"))
    keycloak.WithDataVolume("accessqr-keycloak-data");

var keycloakUrl = keycloak.GetEndpoint("http");
var api = builder.AddProject<Projects.AccessQr_Api>("api")
    .WithReference(database).WaitFor(database)
    .WithReference(blobs).WaitFor(blobs)
    .WithEnvironment("Directory__Provider", "Fake")
    .WithEnvironment("Smtp__Host", ReferenceExpression.Create($"{smtp.Property(EndpointProperty.Host)}"))
    .WithEnvironment("Smtp__Port", ReferenceExpression.Create($"{smtp.Property(EndpointProperty.Port)}"))
    .WithEnvironment("Smtp__Security", "None")
    .WithEnvironment("Smtp__SenderAddress", "noreply@accessqr.example")
    .WithEnvironment("Email__BackofficeBaseUrl", backofficeUrl)
    .WithEnvironment("Email__WebAppBaseUrl", webAppUrl)
    .WithEnvironment("WebApp__BaseUrl", webAppUrl)
    .WaitFor(mailpit)
    .WithEnvironment("Auth__Authority", ReferenceExpression.Create($"{keycloakUrl}/realms/accessqr"))
    .WithEnvironment("Keycloak__BackendClientSecret", backendClientSecret)
    .WaitFor(keycloak)
    .WithHttpHealthCheck("/health");

keycloak.WithEnvironment("ACCESSQR_PASSWORD_RESET_API_URL",
    ReferenceExpression.Create($"http://localhost:{api.GetEndpoint("http").Property(EndpointProperty.Port)}"));

if (builder.ExecutionContext.IsRunMode)
{
    const string mockAppKey = "local-hikcentral-key";
    const string mockAppSecret = "local-hikcentral-secret";
    var hikCentral = builder.AddDockerfile("hikcentral-mock", backendRoot, "HikCentralMock/Dockerfile")
        .WithHttpsEndpoint(targetPort: 8443, name: "https")
        .WithEnvironment("HikCentral__AppKey", mockAppKey)
        .WithEnvironment("HikCentral__AppSecret", mockAppSecret);

    if (builder.Configuration.GetValue<bool>("HikCentralMock:PersistData"))
    {
        hikCentral.WithVolume("accessqr-hikcentral-mock", "/data")
            .WithEnvironment("Mock__DatabasePath", "/data/hikcentral.sqlite");
    }

    api.WithEnvironment("HikCentral__BaseUrl", hikCentral.GetEndpoint("https"))
        .WithEnvironment("HikCentral__AppKey", mockAppKey)
        .WithEnvironment("HikCentral__AppSecret", mockAppSecret)
        .WithEnvironment("HikCentral__UserId", string.Empty)
        .WaitFor(hikCentral);
}

var frontendPath = builder.Configuration["Frontend:Path"];
if (!string.IsNullOrWhiteSpace(frontendPath))
{
    var install = builder.AddExecutable("frontend-install", "pnpm", frontendPath, "install", "--frozen-lockfile");
    var themeBuild = builder.AddExecutable("keycloak-theme-build", "pnpm", frontendPath, "--filter", "keycloak-theme", "build")
        .WaitForCompletion(install);
    keycloak.WithBindMount(
            Path.Combine(frontendPath, "keycloak-theme", "dist_keycloak", "keycloak-theme-for-kc-all-other-versions.jar"),
            "/opt/keycloak/providers/accessqr-theme.jar", isReadOnly: true)
        .WaitForCompletion(themeBuild);

    // The client IDs are fixed by keycloak/realms/accessqr-realm.json.
    AddWebApp("backoffice", "accessqr-backoffice", backofficeUrl, 0);
    AddWebApp("webapp", "accessqr-webapp", webAppUrl, 1);

    void AddWebApp(string name, string clientId, string url, int corsOriginIndex)
    {
        var webApp = builder.AddViteApp(name, Path.Combine(frontendPath, "apps", name))
            .WithPnpm(install: false)
            .WaitForCompletion(install)
            .WithEnvironment("VITE_API_BASE_URL", api.GetEndpoint("http"))
            .WithEndpoint("http", endpoint => endpoint.Port = new Uri(url).Port)
            .WithEnvironment("VITE_OIDC_ISSUER_URL", ReferenceExpression.Create($"{keycloakUrl}/realms/accessqr"))
            .WithEnvironment("VITE_OIDC_CLIENT_ID", clientId)
            .WithEnvironment("VITE_IDLE_TIMEOUT_SECONDS", idleTimeoutSeconds)
            .WaitFor(keycloak)
            .WaitFor(api);
        api.WithEnvironment($"Cors__AllowedOrigins__{corsOriginIndex}", webApp.GetEndpoint("http"));
    }
}

builder.Build().Run();

IResourceBuilder<ParameterResource> AddSecret(string name, ParameterDefault value) =>
    builder.AddParameter(name, value, secret: true, persist: true);

ReferenceExpression OtpSecretData(string name)
{
    var secret = AddSecret(name, new GenerateParameterDefault { MinLength = 20, Special = false });
    return ReferenceExpression.Create($$"""{\"value\":\"{{secret}}\"}""");
}

string CreateMapperProvider()
{
    var jar = Path.Combine(builder.AppHostDirectory, "obj", "keycloak", "accessqr-mappers.jar");
    Directory.CreateDirectory(Path.GetDirectoryName(jar)!);
    File.Delete(jar);
    ZipFile.CreateFromDirectory(Path.Combine(keycloakRoot, "providers", "accessqr-mappers"), jar);
    return jar;
}
