using AccessQr.Api;
using AccessQr.Api.Configuration;
using AccessQr.Api.Errors;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.AddAccessQrInfrastructure();
builder.Services.AddOptions<IdentityOptions>().BindConfiguration(IdentityOptions.Section);
builder.Services.AddOptions<DirectoryOptions>().BindConfiguration(DirectoryOptions.Section);
builder.Services.AddOptions<HikCentralOptions>().BindConfiguration(HikCentralOptions.Section)
    .Validate(options => !options.TrustDevelopmentCertificate
        || builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Testing"),
        "HikCentral development certificate trust is only allowed in Development or Testing.")
    .ValidateOnStart();
builder.Services.AddOptions<CredentialOptions>().BindConfiguration(CredentialOptions.Section);
builder.Services.AddOptions<PeopleOptions>().BindConfiguration(PeopleOptions.Section);
builder.Services.AddOptions<EmailOptions>().BindConfiguration(EmailOptions.Section);
builder.Services.AddAccessQrErrors();

var app = builder.Build();
if (app.Environment.IsDevelopment())
    await app.Services.MigrateAccessQrModulesAsync();

app.UseAccessQrErrors();
app.MapDefaultEndpoints();
await app.RunAsync();

public partial class Program;
