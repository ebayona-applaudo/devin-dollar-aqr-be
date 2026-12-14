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

var frontendPath = builder.Configuration["Frontend:Path"];
if (!string.IsNullOrWhiteSpace(frontendPath))
{
    builder.AddJavaScriptApp("frontend", frontendPath)
        .WithPnpm()
        .WithReference(api)
        .WaitFor(api);
}

builder.Build().Run();
