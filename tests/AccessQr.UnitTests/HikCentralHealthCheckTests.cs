using System.Net;
using AccessQr.Api.Configuration;
using AccessQr.Api.HikCentral;
using AccessQr.SharedKernel.HikCentral;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class HikCentralHealthCheckTests
{
    [Theory]
    [InlineData(HttpStatusCode.OK, HealthStatus.Healthy)]
    [InlineData(HttpStatusCode.ServiceUnavailable, HealthStatus.Degraded)]
    public async Task Concurrent_probes_share_one_refresh_and_cache_either_result_until_expiry(
        HttpStatusCode status, HealthStatus expected)
    {
        using var handler = new BlockingHandler(status);
        using var http = new HttpClient(handler);
        var clock = new ManualClock();
        var settings = Options.Create(new HikCentralOptions
        {
            BaseUrl = new Uri("https://localhost"),
            AppKey = "test-key",
            AppSecret = "test-secret"
        });
        await using var services = new ServiceCollection()
            .AddTransient<IHikCentralClient>(_ => new HikCentralClient(http, settings, clock, NullLogger<HikCentralClient>.Instance))
            .BuildServiceProvider();
        var check = new HikCentralHealthCheck(services.GetRequiredService<IServiceScopeFactory>(), settings, clock);
        var context = new HealthCheckContext();
        using var canceledCaller = new CancellationTokenSource();

        var first = check.CheckHealthAsync(context, canceledCaller.Token);
        var concurrent = Enumerable.Range(0, 8).Select(_ => check.CheckHealthAsync(context)).ToArray();
        Assert.Equal(1, handler.Count);
        Assert.All(concurrent, probe => Assert.False(probe.IsCompleted));
        await canceledCaller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        handler.Release();
        Assert.All(await Task.WhenAll(concurrent), result => Assert.Equal(expected, result.Status));
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(expected, (await check.CheckHealthAsync(context)).Status);
        Assert.Equal(1, handler.Count);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(expected, (await check.CheckHealthAsync(context)).Status);
        Assert.Equal(2, handler.Count);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _timestamp, elapsed.Ticks);
    }

    private sealed class BlockingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _count;

        public int Count => Volatile.Read(ref _count);
        public void Release() => _release.SetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            await _release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent("""{"code":"0","data":{"produceName":"VMSPlatform","softVersion":"V3.0.1"}}""")
            };
        }
    }
}
