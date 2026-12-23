using AccessQr.Api;
using AccessQr.Api.Authentication;
using AccessQr.Api.Configuration;
using AccessQr.Api.Errors;
using AccessQr.Api.HikCentral;
using AccessQr.Api.History;
using AccessQr.Api.Options;
using AccessQr.Audit.Commands;
using AccessQr.Catalogs.Commands;
using AccessQr.CorporateDirectory;
using AccessQr.IdentityAccess.Endpoints;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.SharedKernel.Options;

var app = Program.BuildApplication(args);
if (app.Environment.IsDevelopment())
{
    await app.Services.MigrateAccessQrModulesAsync();
    await app.Services.SeedAccessQrAsync();
    await app.Services.SeedDevelopmentCatalogAsync();
}

await app.RunAsync();

public partial class Program
{
    public static WebApplication BuildApplication(string[] args)
    {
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
        builder.Services.AddHostedService<HikCentralProfileSyncScheduleBootstrap>();
        builder.Services.AddAccessQrErrors();
        builder.Services.AddOptionLists();

        var app = builder.Build();
        app.UseForwardedHeaders();
        app.UseAccessQrErrors();
        app.UseCors();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware<BackofficePermissionMiddleware>();
        app.MapDefaultEndpoints();
        app.MapSessionEndpoints();
        app.MapPasswordLinkEndpoints();
        app.MapPermissionEndpoints();
        app.MapRoleEndpoints();
        app.MapUserEndpoints();
        app.MapVisitFormEndpoints();
        app.MapHikCentralProfileEndpoints();
        app.MapAreaEndpoints();
        app.MapLoginHistoryEndpoints();
        app.MapBuildingEndpoints();
        app.MapOptionListEndpoints();
        return app;
    }
}
