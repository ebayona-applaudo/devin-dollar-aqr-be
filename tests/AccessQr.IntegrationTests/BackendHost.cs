using AccessQr.Api;
using AccessQr.Api.Errors;
using AccessQr.CorporateDirectory;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AccessQr.IntegrationTests;

internal static class BackendHost
{
    public static async Task<WebApplication> StartAsync(string connectionString, DeliveryProbe? probe = null,
        string environment = "Development", IReadOnlyDictionary<string, string?>? settings = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.Configuration["ConnectionStrings:accessqr"] = connectionString;
        builder.Configuration["Directory:Provider"] = nameof(DirectoryProvider.Fake);
        builder.Configuration.AddInMemoryCollection(settings ?? new Dictionary<string, string?>());
        builder.WebHost.UseTestServer();
        builder.AddServiceDefaults();
        builder.Services.AddAccessQrErrors();
        builder.Services.AddSingleton(probe ?? new DeliveryProbe());
        builder.Services.AddModuleDbContext<SampleDbContext>(connectionString, SampleDbContext.Schema);
        builder.AddAccessQrInfrastructure(options =>
        {
            options.Discovery.IncludeAssembly(typeof(BackendHost).Assembly);
        });
        builder.AddCorporateDirectory();

        var app = builder.Build();
        try
        {
            await app.Services.MigrateAccessQrModulesAsync();
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
                await db.Database.ExecuteSqlRawAsync("""
                    IF SCHEMA_ID(N'samples') IS NULL EXEC(N'CREATE SCHEMA [samples]');
                    IF OBJECT_ID(N'samples.Entities', N'U') IS NULL
                        CREATE TABLE [samples].[Entities] ([Id] uniqueidentifier PRIMARY KEY, [Name] nvarchar(max) NOT NULL);
                    """);
            }

            app.UseAccessQrErrors();
            app.MapDefaultEndpoints();
            app.MapGet("/throw", () => ThrowUnexpectedException());
            await app.StartAsync();
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private static string ThrowUnexpectedException() => throw new InvalidOperationException("test exception detail");
}
