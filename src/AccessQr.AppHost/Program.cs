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
    .WithEnvironment("Smtp__Host", ReferenceExpression.Create($"{smtp.Property(EndpointProperty.Host)}"))
    .WithEnvironment("Smtp__Port", ReferenceExpression.Create($"{smtp.Property(EndpointProperty.Port)}"))
    .WaitFor(mailpit)
    .WithHttpHealthCheck("/health");

var frontendPath = builder.Configuration["Frontend:Path"];
if (!string.IsNullOrWhiteSpace(frontendPath))
{
    var oidcIssuerUrl = AddParameterWithDefault("oidc-issuer-url", "http://localhost:8080/realms/accessqr");
    var install = builder.AddExecutable("frontend-install", "pnpm", frontendPath, "install", "--frozen-lockfile");

    AddWebApp("backoffice", "accessqr-backoffice");
    AddWebApp("webapp", "accessqr-webapp");

    void AddWebApp(string name, string defaultClientId)
    {
        var clientId = AddParameterWithDefault($"{name}-oidc-client-id", defaultClientId);
        builder.AddViteApp(name, Path.Combine(frontendPath, "apps", name))
            .WithPnpm(install: false)
            .WaitForCompletion(install)
            .WithEnvironment("VITE_API_BASE_URL", api.GetEndpoint("http"))
            .WithEnvironment("VITE_OIDC_ISSUER_URL", oidcIssuerUrl)
            .WithEnvironment("VITE_OIDC_CLIENT_ID", clientId)
            .WaitFor(api);
    }

    IResourceBuilder<ParameterResource> AddParameterWithDefault(string name, string defaultValue) =>
        builder.AddParameter(name, builder.Configuration[$"Parameters:{name}"] ?? defaultValue);
}

builder.Build().Run();
