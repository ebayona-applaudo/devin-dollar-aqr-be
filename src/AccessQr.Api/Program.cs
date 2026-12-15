using AccessQr.Api;
using AccessQr.Api.Authentication;
using AccessQr.Api.Configuration;
using AccessQr.Api.Errors;
using AccessQr.Api.HikCentral;
using AccessQr.Audit.Commands;
using AccessQr.CorporateDirectory;
using AccessQr.IdentityAccess.Endpoints;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.AddAccessQrInfrastructure();
builder.AddAccessQrAuthentication();
builder.AddCorporateDirectory();
builder.Services.AddOptions<IdentityOptions>().BindConfiguration(IdentityOptions.Section);
builder.AddHikCentral();
builder.Services.AddOptions<CredentialOptions>().BindConfiguration(CredentialOptions.Section);
builder.Services.AddOptions<PeopleOptions>().BindConfiguration(PeopleOptions.Section);
builder.Services.AddOptions<EmailOptions>().BindConfiguration(EmailOptions.Section);
builder.Services.AddHostedService<LoginRecordPurgeBootstrap>();
builder.Services.AddHostedService<KeycloakEventsBootstrap>();
builder.Services.AddAccessQrErrors();

var app = builder.Build();
if (app.Environment.IsDevelopment())
{
    await app.Services.MigrateAccessQrModulesAsync();
    await app.Services.SeedAccessQrAsync();
}

app.UseForwardedHeaders();
app.UseAccessQrErrors();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.MapDefaultEndpoints();
app.MapSessionEndpoints();
app.MapPermissionEndpoints();
await app.RunAsync();

public partial class Program;
