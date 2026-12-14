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
var api = builder.AddProject<Projects.AccessQr_Api>("api")
    .WithReference(database).WaitFor(database)
    .WithReference(blobs).WaitFor(blobs)
    .WithEnvironment("Directory__Provider", "Fake")
    .WithEnvironment("Smtp__Host", ReferenceExpression.Create($"{smtp.Property(EndpointProperty.Host)}"))
    .WithEnvironment("Smtp__Port", ReferenceExpression.Create($"{smtp.Property(EndpointProperty.Port)}"))
    .WaitFor(mailpit)
    .WithHttpHealthCheck("/health");

if (builder.ExecutionContext.IsRunMode)
{
    const string mockAppKey = "local-hikcentral-key";
    const string mockAppSecret = "local-hikcentral-secret";
    var backendRoot = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "../.."));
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
    var oidcIssuerUrl = AddParameterWithDefault("oidc-issuer-url", "http://localhost:8080/realms/accessqr");
    var install = builder.AddExecutable("frontend-install", "pnpm", frontendPath, "install", "--frozen-lockfile");

    AddWebApp("backoffice", "accessqr-backoffice", 0);
    AddWebApp("webapp", "accessqr-webapp", 1);

    void AddWebApp(string name, string defaultClientId, int corsOriginIndex)
    {
        var clientId = AddParameterWithDefault($"{name}-oidc-client-id", defaultClientId);
        var webApp = builder.AddViteApp(name, Path.Combine(frontendPath, "apps", name))
            .WithPnpm(install: false)
            .WaitForCompletion(install)
            .WithEnvironment("VITE_API_BASE_URL", api.GetEndpoint("http"))
            .WithEnvironment("VITE_OIDC_ISSUER_URL", oidcIssuerUrl)
            .WithEnvironment("VITE_OIDC_CLIENT_ID", clientId)
            .WaitFor(api);
        api.WithEnvironment($"Cors__AllowedOrigins__{corsOriginIndex}", webApp.GetEndpoint("http"));
    }

    IResourceBuilder<ParameterResource> AddParameterWithDefault(string name, string defaultValue) =>
        builder.AddParameter(name, builder.Configuration[$"Parameters:{name}"] ?? defaultValue);
}

builder.Build().Run();
