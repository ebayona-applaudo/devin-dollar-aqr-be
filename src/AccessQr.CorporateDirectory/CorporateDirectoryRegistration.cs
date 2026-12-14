using AccessQr.CorporateDirectory.Fake;
using AccessQr.CorporateDirectory.Graph;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AccessQr.CorporateDirectory;

public static class CorporateDirectoryRegistration
{
    public static void AddCorporateDirectory(this IHostApplicationBuilder builder)
    {
        var section = builder.Configuration.GetSection(DirectoryOptions.Section);
        builder.Services.AddOptions<DirectoryOptions>().Bind(section);
        var graph = builder.Services.AddOptions<MicrosoftGraphOptions>().BindConfiguration(MicrosoftGraphOptions.Section);
        var options = section.Get<DirectoryOptions>() ?? new DirectoryOptions();

        if (options.Provider == DirectoryProvider.Fake)
        {
            if (builder.Environment.IsProduction())
                throw new InvalidOperationException(
                    "Directory:Provider 'Fake' is not allowed in the Production environment; use 'Graph'.");

            var seed = DirectorySeed.Load(DirectorySeed.ResolvePath(options.SeedPath), options);
            builder.Services.AddSingleton(new FakeCorporateDirectory(seed));
            builder.Services.AddSingleton<ICorporateDirectory>(services =>
                services.GetRequiredService<FakeCorporateDirectory>());
            return;
        }

        graph.Validate(settings => !string.IsNullOrWhiteSpace(settings.TenantId) &&
                    !string.IsNullOrWhiteSpace(settings.ClientId) && !string.IsNullOrWhiteSpace(settings.ClientSecret),
                "MicrosoftGraph:TenantId, MicrosoftGraph:ClientId and MicrosoftGraph:ClientSecret must be configured " +
                "when Directory:Provider is 'Graph'.")
            .ValidateOnStart();
        builder.Services.AddSingleton<ICorporateDirectory>(services => new GraphCorporateDirectory(
            GraphCorporateDirectory.CreateHttpClient(),
            services.GetRequiredService<IOptions<DirectoryOptions>>(),
            services.GetRequiredService<IOptions<MicrosoftGraphOptions>>(),
            services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<ILogger<GraphCorporateDirectory>>()));
    }
}
