using AccessQr.Audit.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wolverine;

namespace AccessQr.Audit.Commands;

public sealed class LoginHistoryRetentionOptions
{
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(90);
    public TimeOnly PurgeTimeUtc { get; set; } = new(3, 0);
    public string MessagingConnectionString { get; set; } = string.Empty;
    public string PurgeConnectionString { get; set; } = string.Empty;
}

public sealed record PurgeExpiredLoginRecords(bool ScheduleNext = true);

public interface ILoginRecordPurgeStore
{
    Task<int> DeleteOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken = default);
}

public sealed class SqlLoginRecordPurgeStore(IOptions<LoginHistoryRetentionOptions> options) : ILoginRecordPurgeStore
{
    public async Task<int> DeleteOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken = default)
    {
        var connectionString = options.Value.PurgeConnectionString;
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Login history purge connection string must be configured.");

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"DELETE FROM [{AuditDbContext.Schema}].[{AuditDbContext.LoginRecordsTable}] WHERE [OccurredAtUtc] < @cutoffUtc",
            connection);
        command.Parameters.AddWithValue("@cutoffUtc", cutoffUtc.ToUniversalTime());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

public static class LoginRecordPurgeSchedule
{
    public static DateTimeOffset NextRunUtc(DateTimeOffset nowUtc, TimeOnly purgeTimeUtc)
    {
        var utc = nowUtc.ToUniversalTime();
        var today = new DateTimeOffset(
            utc.Year, utc.Month, utc.Day,
            purgeTimeUtc.Hour, purgeTimeUtc.Minute, purgeTimeUtc.Second,
            TimeSpan.Zero);
        return today > utc ? today : today.AddDays(1);
    }
}

public static class PurgeExpiredLoginRecordsHandler
{
    public static async Task Handle(
        PurgeExpiredLoginRecords command,
        ILoginRecordPurgeStore store,
        IOptions<LoginHistoryRetentionOptions> options,
        IUtcClock clock,
        IMessageContext messages,
        ILogger<PurgeExpiredLoginRecords> logger,
        CancellationToken cancellationToken)
    {
        var retention = options.Value.Retention > TimeSpan.Zero
            ? options.Value.Retention
            : TimeSpan.FromDays(90);
        var nowUtc = clock.UtcNow;
        var cutoffUtc = nowUtc - retention;

        var deleted = await store.DeleteOlderThanAsync(cutoffUtc, cancellationToken);
        if (deleted > 0)
            logger.LogInformation("Purged {Count} login records older than {CutoffUtc:O}.", deleted, cutoffUtc);
        else
            logger.LogDebug("Login record retention purge found no records older than {CutoffUtc:O}.", cutoffUtc);

        if (command.ScheduleNext)
        {
            var nextRunUtc = LoginRecordPurgeSchedule.NextRunUtc(nowUtc, options.Value.PurgeTimeUtc);
            await messages.ScheduleAsync(new PurgeExpiredLoginRecords(ScheduleNext: true), nextRunUtc);
        }
    }
}

public sealed class LoginRecordPurgeBootstrap(
    IServiceScopeFactory scopeFactory,
    IOptions<LoginHistoryRetentionOptions> options,
    IUtcClock clock,
    ILogger<LoginRecordPurgeBootstrap> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var connectionString = options.Value.MessagingConnectionString;
        if (string.IsNullOrWhiteSpace(connectionString))
            return;

        if (await IsAlreadyScheduledAsync(connectionString, cancellationToken))
            return;

        var nextRunUtc = LoginRecordPurgeSchedule.NextRunUtc(clock.UtcNow, options.Value.PurgeTimeUtc);
        await using var scope = scopeFactory.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        await bus.ScheduleAsync(new PurgeExpiredLoginRecords(ScheduleNext: true), nextRunUtc);
        logger.LogInformation("Scheduled daily login record retention purge for {NextRunUtc:O}.", nextRunUtc);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static async Task<bool> IsAlreadyScheduledAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("""
            IF OBJECT_ID(N'messaging.wolverine_incoming_envelopes', N'U') IS NULL
                SELECT 0;
            ELSE
                SELECT COUNT(1) FROM [messaging].[wolverine_incoming_envelopes]
                WHERE [message_type] LIKE N'%PurgeExpiredLoginRecords%' AND [status] = N'Scheduled';
            """, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) > 0;
    }
}
