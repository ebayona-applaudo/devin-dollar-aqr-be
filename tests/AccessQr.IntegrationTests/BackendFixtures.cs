using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;
using Xunit;

namespace AccessQr.IntegrationTests;

[CollectionDefinition(Name)]
public sealed class BackendCollection : ICollectionFixture<BackendFixtures>
{
    public const string Name = "Backend dependencies";
}

public sealed class BackendFixtures : IAsyncLifetime
{
    public const string MockAppKey = "test-hikcentral-key";
    public const string MockAppSecret = "test-hikcentral-secret";

    private readonly MsSqlContainer _server = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
    private readonly IFutureDockerImage _mockImage = new ImageFromDockerfileBuilder()
        .WithContextDirectory(RepositoryRoot())
        .WithDockerfileDirectory(RepositoryRoot())
        .WithDockerfile("HikCentralMock/Dockerfile")
        .WithName($"accessqr-hikcentral-mock-tests:{Guid.NewGuid():N}")
        .Build();
    private IContainer? _mock;

    public KeycloakFixture Keycloak { get; } = new();
    public Uri MockBaseUrl => new UriBuilder("https", _mock!.Hostname, _mock.GetMappedPublicPort(8443)).Uri;
    internal IContainer MockContainer => _mock!;

    public Task InitializeAsync() => Task.WhenAll(_server.StartAsync(), StartMockAsync(), Keycloak.StartAsync());

    public async Task DisposeAsync()
    {
        try
        {
            await Task.WhenAll(_server.DisposeAsync().AsTask(), _mock?.DisposeAsync().AsTask() ?? Task.CompletedTask,
                Keycloak.DisposeAsync().AsTask());
        }
        finally
        {
            await _mockImage.DisposeAsync();
        }
    }

    public async Task RestartMockAsync()
    {
        await _mock!.StopAsync();
        await _mock.StartAsync();
    }

    public async Task<HttpClient> CreateMockClientAsync()
    {
        var pem = Encoding.UTF8.GetString(await _mock!.ReadFileAsync("/tmp/hikcentral-mock.pem"));
        using var certificate = X509Certificate2.CreateFromPem(pem);
        var thumbprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, remote, _, errors) =>
                remote is not null
                && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None
                && remote.GetCertHashString(HashAlgorithmName.SHA256) == thumbprint
        };
        return new HttpClient(handler) { BaseAddress = MockBaseUrl };
    }

    public string NewDatabase() => new SqlConnectionStringBuilder(_server.GetConnectionString())
    {
        InitialCatalog = $"accessqr_{Guid.NewGuid():N}"
    }.ConnectionString;

    private async Task StartMockAsync()
    {
        await _mockImage.CreateAsync();
        _mock = new ContainerBuilder(_mockImage)
            .WithEnvironment("HikCentral__AppKey", MockAppKey)
            .WithEnvironment("HikCentral__AppSecret", MockAppSecret)
            .WithPortBinding(8443, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Now listening on: https://"))
            .Build();
        await _mock.StartAsync();
    }

    public static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AccessQr.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("The Access QR repository root was not found.");
    }
}
