using AccessQr.Api;
using AccessQr.Api.Configuration;
using AccessQr.Api.Errors;
using AccessQr.Api.HikCentral;
using AccessQr.CorporateDirectory;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.AddAccessQrInfrastructure();
builder.AddCorporateDirectory();
builder.Services.AddOptions<IdentityOptions>().BindConfiguration(IdentityOptions.Section);
builder.AddHikCentral();
builder.Services.AddOptions<CredentialOptions>().BindConfiguration(CredentialOptions.Section);
builder.Services.AddOptions<PeopleOptions>().BindConfiguration(PeopleOptions.Section);
builder.Services.AddOptions<EmailOptions>().BindConfiguration(EmailOptions.Section);
builder.Services.AddAccessQrErrors();

var app = builder.Build();
if (app.Environment.IsDevelopment())
    await app.Services.MigrateAccessQrModulesAsync();

app.UseAccessQrErrors();
app.UseCors();
app.MapDefaultEndpoints();
await app.RunAsync();

public partial class Program;
