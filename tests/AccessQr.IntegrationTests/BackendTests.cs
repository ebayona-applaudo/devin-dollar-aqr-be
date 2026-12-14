using System.Net;
using System.Net.Http.Json;
using AccessQr.Audit.Persistence;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Xunit;

namespace AccessQr.IntegrationTests;

[Collection(BackendCollection.Name)]
public sealed class BackendTests(BackendFixtures sql)
{
    [Fact]
    public async Task Migrations_apply_in_distinct_schemas()
    {
        var connectionString = sql.NewDatabase();
        await using var app = await BackendHost.StartAsync(connectionString);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT s.name FROM sys.schemas s JOIN sys.tables t ON s.schema_id = t.schema_id
            WHERE t.name = N'__EFMigrationsHistory' ORDER BY s.name
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var schemas = new List<string>();
        while (await reader.ReadAsync())
            schemas.Add(reader.GetString(0));

        Assert.Equal(new[] { "audit", "catalogs", "credentials", "identity_access", "notifications", "people", "visits" }, schemas);
    }

    [Fact]
    public async Task Command_commits_audit_and_delivers_message_only_after_business_commit()
    {
        await using var app = await BackendHost.StartAsync(sql.NewDatabase());
        var probe = app.Services.GetRequiredService<DeliveryProbe>();
        await using var scope = app.Services.CreateAsyncScope();
        var id = await SeedAsync(scope.ServiceProvider);
        var messages = scope.ServiceProvider.GetRequiredService<IMessageBus>();

        await messages.InvokeAsync(new RenameSample(id, "Committed", false));
        await WaitUntilAsync(() => probe.Delivered.ContainsKey(id));
        Assert.Equal("Committed", probe.Delivered[id]);

        var db = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
        Assert.Equal("Committed", (await db.Entities.AsNoTracking().SingleAsync()).Name);
        var audit = await db.Set<AuditRecord>().AsNoTracking().SingleAsync();
        Assert.Equal("operator-1", audit.Actor);
        Assert.Equal("rename", audit.Action);
        Assert.Equal(nameof(SampleEntity), audit.EntityType);
        Assert.Equal(id.ToString(), audit.EntityId);
        Assert.Equal("\"Original\"", audit.BeforeJson);
        Assert.Equal("\"Committed\"", audit.AfterJson);
        Assert.Equal(TimeSpan.Zero, audit.OccurredAtUtc.Offset);
        Assert.Equal("192.0.2.1", audit.IpAddress);
        Assert.Equal(id.ToString(), audit.CorrelationId);

        var auditDb = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
        Assert.Equal(audit.Id, (await auditDb.Set<AuditRecord>().SingleAsync()).Id);
    }

    [Fact]
    public async Task Handler_failure_rolls_back_flushed_entity_and_audit_and_does_not_deliver_message()
    {
        var connectionString = sql.NewDatabase();
        await using var app = await BackendHost.StartAsync(connectionString);
        var probe = app.Services.GetRequiredService<DeliveryProbe>();
        await using var scope = app.Services.CreateAsyncScope();
        var id = await SeedAsync(scope.ServiceProvider);
        var messages = scope.ServiceProvider.GetRequiredService<IMessageBus>();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => messages.InvokeAsync(new RenameSample(id, "Rolled back", true)));

        var db = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
        Assert.Equal("Original", (await db.Entities.AsNoTracking().SingleAsync()).Name);
        Assert.Empty(await db.Set<AuditRecord>().AsNoTracking().ToListAsync());
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT (SELECT COUNT(*) FROM messaging.wolverine_outgoing_envelopes)
                 + (SELECT COUNT(*) FROM messaging.wolverine_incoming_envelopes)
            """, connection);
        Assert.Equal(0, (int)(await command.ExecuteScalarAsync())!);
        Assert.Empty(probe.Delivered);
    }

    [Fact]
    public async Task Audit_modification_and_deletion_are_rejected()
    {
        await using var app = await BackendHost.StartAsync(sql.NewDatabase());
        await using var scope = app.Services.CreateAsyncScope();
        var id = await SeedAsync(scope.ServiceProvider);
        await scope.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync(new RenameSample(id, "Changed", false));

        var db = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
        var audit = await db.Set<AuditRecord>().SingleAsync();
        db.Entry(audit).Property(record => record.Actor).CurrentValue = "tampered";
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();
        db.Remove(await db.Set<AuditRecord>().SingleAsync());
        Assert.Throws<InvalidOperationException>(() => db.SaveChanges());
        db.ChangeTracker.Clear();

        Assert.Equal("operator-1", (await db.Set<AuditRecord>().SingleAsync()).Actor);
    }

    [Fact]
    public async Task Scheduled_message_survives_restart_and_runs_once_after_its_utc_due_time()
    {
        var connectionString = sql.NewDatabase();
        var id = Guid.NewGuid();
        DateTimeOffset due;
        var firstProbe = new DeliveryProbe();

        await using (var first = await BackendHost.StartAsync(connectionString, firstProbe))
        {
            await using var scope = first.Services.CreateAsyncScope();
            due = DateTimeOffset.UtcNow.AddSeconds(12);
            var messages = scope.ServiceProvider.GetRequiredService<IMessageBus>();
            await messages.ScheduleAsync(new ScheduledSample(id), due);

            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand("SELECT COUNT(*) FROM messaging.wolverine_incoming_envelopes", connection);
            Assert.Equal(1, (int)(await command.ExecuteScalarAsync())!);
            await first.StopAsync();
        }

        Assert.Empty(firstProbe.Scheduled);
        var nextProbe = new DeliveryProbe();
        await using (var restarted = await BackendHost.StartAsync(connectionString, nextProbe))
        {
            await WaitUntilAsync(() => !nextProbe.Scheduled.IsEmpty);
            await restarted.StopAsync();
        }

        var delivery = Assert.Single(nextProbe.Scheduled);
        Assert.Equal(id, delivery.Id);
        Assert.True(delivery.At >= due, $"Delivered at {delivery.At:O} before {due:O}.");
        Assert.Equal(TimeSpan.Zero, delivery.At.Offset);
    }

    [Fact]
    public async Task Health_and_error_responses_use_the_api_contract()
    {
        await using var app = await BackendHost.StartAsync(sql.NewDatabase());
        using var client = app.GetTestClient();
        using var ready = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal("Healthy", (await ready.Content.ReadFromJsonAsync<HealthResponse>())?.Status);

        using var missing = await client.GetAsync("/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("NOT_FOUND", (await missing.Content.ReadFromJsonAsync<ApiError>())?.Error);

        using var unexpected = await client.GetAsync("/throw");
        Assert.Equal(HttpStatusCode.InternalServerError, unexpected.StatusCode);
        Assert.Equal("INTERNAL_ERROR", (await unexpected.Content.ReadFromJsonAsync<ApiError>())?.Error);
        var body = await unexpected.Content.ReadAsStringAsync();
        Assert.DoesNotContain("test exception detail", body);
        Assert.DoesNotContain(nameof(InvalidOperationException), body);
    }

    private static async Task<Guid> SeedAsync(IServiceProvider services)
    {
        var db = services.GetRequiredService<SampleDbContext>();
        var id = Guid.NewGuid();
        db.Entities.Add(new SampleEntity { Id = id, Name = "Original" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return id;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (!condition())
            await Task.Delay(100, deadline.Token);
    }

    private sealed record HealthResponse(string Status);
}
