using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;
using Xunit;

namespace AccessQr.IntegrationTests;

public sealed class SqlServerFixture : IAsyncLifetime
{
    private readonly MsSqlContainer _server = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();

    public Task InitializeAsync() => _server.StartAsync();

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    public string NewDatabase() => new SqlConnectionStringBuilder(_server.GetConnectionString())
    {
        InitialCatalog = $"accessqr_{Guid.NewGuid():N}"
    }.ConnectionString;
}
