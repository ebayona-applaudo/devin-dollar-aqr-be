using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using AccessQr.Api.Configuration;
using AccessQr.SharedKernel.HikCentral;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace AccessQr.Api.HikCentral;

public static class HikCentralRegistration
{
    public static void AddHikCentral(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<HikCentralOptions>().BindConfiguration(HikCentralOptions.Section)
            .PostConfigure(options => options.SetDefaultRetryDelays())
            .Validate(options => !options.TrustDevelopmentCertificate
                || builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Testing"),
                "HikCentral development certificate trust is only allowed in Development or Testing.")
            .Validate(options => IsTimerDelay(options.CallTimeout) && options.CallTimeout > TimeSpan.Zero
                && IsTimerDelay(options.HealthCheckTimeout) && options.HealthCheckTimeout > TimeSpan.Zero
                && options.RetryDelays.All(IsTimerDelay), "HikCentral timeout and retry delays must be valid timer durations.")
            .Validate(options => options.HealthCheckCacheDuration > TimeSpan.Zero, "HikCentral health check cache duration must be positive.")
            .ValidateOnStart();

        var clientBuilder = builder.Services.AddHttpClient<IHikCentralClient, HikCentralClient>(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(services => CreateHandler(services.GetRequiredService<IOptions<HikCentralOptions>>().Value))
            .RemoveAllLoggers();
#pragma warning disable EXTEXP0001
        clientBuilder.RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001

        builder.Services.AddSingleton<HikCentralHealthCheck>();
        builder.Services.AddHealthChecks().AddCheck<HikCentralHealthCheck>("hikcentral", failureStatus: HealthStatus.Degraded);
    }

    private static HttpClientHandler CreateHandler(HikCentralOptions options)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        if (options.TrustDevelopmentCertificate)
            handler.ServerCertificateCustomValidationCallback = (_, certificate, chain, errors) =>
                errors == SslPolicyErrors.None
                || (errors == SslPolicyErrors.RemoteCertificateChainErrors && certificate is not null && chain is not null
                    && chain.ChainElements.Count == 1 && certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData)
                    && chain.ChainStatus.Length > 0 && chain.ChainStatus.All(status => status.Status == X509ChainStatusFlags.UntrustedRoot));
        return handler;
    }

    private static bool IsTimerDelay(TimeSpan duration) =>
        duration >= TimeSpan.Zero && duration.TotalMilliseconds <= uint.MaxValue - 1;
}
