using HikCentralMock;

var builder = WebApplication.CreateBuilder(args);
var appKey = builder.Configuration["HikCentral:AppKey"];
var appSecret = builder.Configuration["HikCentral:AppSecret"];
if (string.IsNullOrWhiteSpace(appKey) || string.IsNullOrWhiteSpace(appSecret))
    throw new InvalidOperationException("Configure HikCentral:AppKey and HikCentral:AppSecret for the mock.");

using var certificate = MockCertificate.Create();
builder.WebHost.ConfigureKestrel(options =>
    options.ListenAnyIP(8443, endpoint => endpoint.UseHttps(certificate)));
var certificatePath = builder.Configuration["Mock:CertificatePath"] ?? Path.Combine(Path.GetTempPath(), "hikcentral-mock.pem");
File.WriteAllText(certificatePath, certificate.ExportCertificatePem());

var databasePath = builder.Configuration["Mock:DatabasePath"] ?? ":memory:";
using var store = new MockStore(databasePath);

var app = builder.Build();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/artemis/api", StringComparison.OrdinalIgnoreCase)
        && ArtemisSignature.Validate(context.Request, appKey, appSecret) is { } error)
    {
        await error.ExecuteAsync(context);
        return;
    }

    await next(context);
});

MockEndpoints.Map(app, store);
app.Run();
