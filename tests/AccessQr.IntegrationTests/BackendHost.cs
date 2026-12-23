using AccessQr.Api;
using AccessQr.Api.Authentication;
using AccessQr.Api.Configuration;
using AccessQr.Api.Errors;
using AccessQr.Api.HikCentral;
using AccessQr.CorporateDirectory;
using AccessQr.IdentityAccess.Endpoints;
using AccessQr.IdentityAccess.Permissions;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;

namespace AccessQr.IntegrationTests;

internal static class BackendHost
{
    public static async Task<WebApplication> StartAsync(string connectionString, DeliveryProbe? probe = null,
        string environment = "Development", IReadOnlyDictionary<string, string?>? settings = null,
        bool useTestServer = true, Action<IServiceCollection>? configureServices = null,
        Action<ILoggingBuilder>? configureLogging = null, Action<WebApplication>? mapEndpoints = null,
        Action<WolverineOptions>? configureMessaging = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.Configuration["ConnectionStrings:accessqr"] = connectionString;
        builder.Configuration["Directory:Provider"] = nameof(DirectoryProvider.Fake);
        builder.Configuration["Auth:Authority"] = "http://127.0.0.1:9/realms/accessqr";
        builder.Configuration["Auth:RequireHttpsMetadata"] = "false";
        builder.Configuration.AddInMemoryCollection(settings ?? new Dictionary<string, string?>());
        if (useTestServer)
            builder.WebHost.UseTestServer();
        else
            builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.AddServiceDefaults();
        builder.Services.AddAccessQrErrors();
        builder.Services.AddSingleton(probe ?? new DeliveryProbe());
        builder.Services.AddSingleton<ProfileSyncEvents>();
        builder.Services.AddModuleDbContext<SampleDbContext>(connectionString, SampleDbContext.Schema);
        builder.AddAccessQrInfrastructure(options =>
        {
            options.Discovery.IncludeAssembly(typeof(BackendHost).Assembly);
            configureMessaging?.Invoke(options);
        });
        builder.AddCorporateDirectory();
        builder.AddAccessQrAuthentication();
        if (settings?.ContainsKey("HikCentral:BaseUrl") == true)
            builder.AddHikCentral();
        configureServices?.Invoke(builder.Services);
        configureLogging?.Invoke(builder.Logging);

        var app = builder.Build();
        try
        {
            await app.Services.MigrateAccessQrModulesAsync();
            await app.Services.SeedAccessQrAsync();
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
                await db.Database.ExecuteSqlRawAsync("""
                    IF SCHEMA_ID(N'samples') IS NULL EXEC(N'CREATE SCHEMA [samples]');
                    IF OBJECT_ID(N'samples.Entities', N'U') IS NULL
                        CREATE TABLE [samples].[Entities] ([Id] uniqueidentifier PRIMARY KEY, [Name] nvarchar(max) NOT NULL);
                    IF OBJECT_ID(N'samples.ExportSamples', N'U') IS NULL
                        CREATE TABLE [samples].[ExportSamples] ([Id] uniqueidentifier PRIMARY KEY,
                            [Name] nvarchar(200) NOT NULL, [Active] bit NOT NULL, [CreatedAt] datetimeoffset NOT NULL);
                    """);
            }

            app.UseForwardedHeaders();
            app.UseAccessQrErrors();
            app.UseCors();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseMiddleware<BackofficePermissionMiddleware>();
            app.UseRateLimiter();
            app.MapDefaultEndpoints();
            app.MapSessionEndpoints();
            app.MapPasswordLinkEndpoints();
            app.MapPermissionEndpoints();
            app.MapVisitFormEndpoints();
            app.MapHikCentralProfileEndpoints();
            app.MapAreaEndpoints();
            app.MapBuildingEndpoints();
            app.MapGet("/throw", () => ThrowUnexpectedException());
            app.MapGet("/test/user-time-offset", (UserTimeOffset offset) => offset.Hours);
            mapEndpoints?.Invoke(app);
            await app.StartAsync();
            return app;
        }
        catch (Exception ex)
        {
            try
            {
                await app.DisposeAsync();
            }
            catch (Exception disposeEx)
            {
                throw new AggregateException(ex, disposeEx);
            }
            throw;
        }
    }

    private static string ThrowUnexpectedException() => throw new InvalidOperationException("test exception detail");
}
