using AccessQr.Catalogs.Domain;
using AccessQr.Catalogs.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Util;

namespace AccessQr.Catalogs.Commands;

public sealed class HikCentralProfileSyncScheduleOptions
{
    public const string Section = "HikCentralProfileSyncSchedule";
    public bool Enabled { get; set; } = true;
    public TimeOnly DailyTimeUtc { get; set; } = new(2, 0);
    public string SystemActorEmail { get; set; } = "system@accessqr";
    public int MaxLatenessMinutes { get; set; } = 10;
}

public sealed record RunScheduledProfileSync(DateTimeOffset DueAtUtc);

public static class ProfileSyncSchedule
{
    public const string SystemOriginIp = "system";

    public static DateTimeOffset NextOccurrenceUtc(DateTimeOffset nowUtc, TimeOnly dailyTimeUtc)
    {
        var utc = nowUtc.ToUniversalTime();
        var today = new DateTimeOffset(DateOnly.FromDateTime(utc.UtcDateTime), dailyTimeUtc, TimeSpan.Zero);
        return today > utc ? today : today.AddDays(1);
    }
}

public interface IHikCentralProfileSync
{
    Task<HikCentralProfileSyncOutcome> RunAsync(SyncHikCentralProfiles command, CancellationToken cancellationToken);
}

public sealed class HikCentralProfileSync(IMessageBus bus) : IHikCentralProfileSync
{
    public Task<HikCentralProfileSyncOutcome> RunAsync(SyncHikCentralProfiles command,
        CancellationToken cancellationToken) =>
        bus.InvokeAsync<HikCentralProfileSyncOutcome>(command, cancellationToken);
}

public interface IHikCentralProfileSyncScheduler
{
    Task ScheduleNextAsync(CancellationToken cancellationToken);

    Task RestoreMissingAsync(CancellationToken cancellationToken);
}

public sealed class HikCentralProfileSyncScheduler(
    IServiceScopeFactory scopes,
    IOptionsMonitor<HikCentralProfileSyncScheduleOptions> options,
    IUtcClock clock,
    ILogger<HikCentralProfileSyncScheduler> logger) : IHikCentralProfileSyncScheduler
{
    private const string LockName = "HikCentralProfileSyncSchedule";
    private static readonly string MessageType = typeof(RunScheduledProfileSync).ToMessageTypeName();

    public async Task ScheduleNextAsync(CancellationToken cancellationToken)
    {
        var settings = options.CurrentValue;
        var nowUtc = clock.UtcNow;
        DateTimeOffset? nextUtc = settings.Enabled
            ? ProfileSyncSchedule.NextOccurrenceUtc(nowUtc, settings.DailyTimeUtc)
            : null;

        await using var scope = scopes.CreateAsyncScope();
        await using var connection = await OpenLockedAsync(scope, cancellationToken);

        await using var replace = new SqlCommand("""
            DELETE FROM [messaging].[wolverine_incoming_envelopes]
            WHERE [message_type] = @type AND [status] = N'Scheduled' AND [execution_time] > @now
                AND (@next IS NULL OR [execution_time] <> @next);
            SELECT @@ROWCOUNT, (SELECT COUNT(1) FROM [messaging].[wolverine_incoming_envelopes]
                WHERE [message_type] = @type AND [status] = N'Scheduled' AND [execution_time] = @next);
            """, connection);
        replace.Parameters.AddWithValue("@type", MessageType);
        replace.Parameters.AddWithValue("@now", nowUtc);
        replace.Parameters.AddWithValue("@next", (object?)nextUtc ?? DBNull.Value);
        int removed, pending;
        await using (var reader = await replace.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            (removed, pending) = (reader.GetInt32(0), reader.GetInt32(1));
        }

        if (nextUtc is not { } dueAtUtc)
        {
            if (removed > 0)
                logger.LogInformation("Scheduled profile sync is disabled; the pending occurrence was removed.");
            return;
        }

        if (pending > 0)
            return;

        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        await bus.ScheduleAsync(new RunScheduledProfileSync(dueAtUtc), dueAtUtc);
        logger.LogInformation("Next scheduled profile sync is due at {DueAtUtc:O}.", dueAtUtc);
    }

    public async Task RestoreMissingAsync(CancellationToken cancellationToken)
    {
        var settings = options.CurrentValue;
        if (!settings.Enabled)
            return;

        await using var scope = scopes.CreateAsyncScope();
        await using var connection = await OpenLockedAsync(scope, cancellationToken);
        await using var count = new SqlCommand("""
            SELECT COUNT(1) FROM [messaging].[wolverine_incoming_envelopes]
            WHERE [message_type] = @type AND [status] = N'Scheduled';
            """, connection);
        count.Parameters.AddWithValue("@type", MessageType);
        if (Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken)) > 0)
            return;

        var dueAtUtc = ProfileSyncSchedule.NextOccurrenceUtc(clock.UtcNow, settings.DailyTimeUtc);
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        await bus.ScheduleAsync(new RunScheduledProfileSync(dueAtUtc), dueAtUtc);
        logger.LogWarning("No scheduled profile sync was pending; restored the one due at {DueAtUtc:O}.", dueAtUtc);
    }

    private static async Task<SqlConnection> OpenLockedAsync(AsyncServiceScope scope,
        CancellationToken cancellationToken)
    {
        var db = scope.ServiceProvider.GetRequiredService<CatalogsDbContext>();
        var builder = new SqlConnectionStringBuilder(db.Database.GetConnectionString()) { Pooling = false };
        var connection = new SqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await AcquireAsync(connection, cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task AcquireAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("sp_getapplock", connection)
        {
            CommandType = System.Data.CommandType.StoredProcedure
        };
        command.Parameters.AddWithValue("@Resource", LockName);
        command.Parameters.AddWithValue("@LockMode", "Exclusive");
        command.Parameters.AddWithValue("@LockOwner", "Session");
        command.Parameters.AddWithValue("@LockTimeout", 30_000);
        var result = command.Parameters.Add("@Result", System.Data.SqlDbType.Int);
        result.Direction = System.Data.ParameterDirection.ReturnValue;
        await command.ExecuteNonQueryAsync(cancellationToken);
        if ((int)result.Value < 0)
            throw new TimeoutException("Could not acquire the profile sync schedule lock.");
    }
}

public static class RunScheduledProfileSyncHandler
{
    [NonTransactional]
    [MaximumAttempts(1)]
    public static async Task Handle(RunScheduledProfileSync message, IHikCentralProfileSync sync,
        IHikCentralProfileSyncScheduler scheduler, IOptionsMonitor<HikCentralProfileSyncScheduleOptions> options,
        IUtcClock clock, ILogger<RunScheduledProfileSync> logger, CancellationToken cancellationToken)
    {
        try
        {
            await RunAsync(message, sync, options.CurrentValue, clock, logger, cancellationToken);
        }
        catch (Exception error)
        {
            logger.LogError("Scheduled profile sync due at {DueAtUtc:O} failed ({ErrorType}).",
                message.DueAtUtc, error.GetType().Name);
        }

        try
        {
            await scheduler.ScheduleNextAsync(cancellationToken);
        }
        catch (Exception error)
        {
            logger.LogError("Could not schedule the next profile sync after {DueAtUtc:O} ({ErrorType}).",
                message.DueAtUtc, error.GetType().Name);
        }
    }

    private static async Task RunAsync(RunScheduledProfileSync message, IHikCentralProfileSync sync,
        HikCentralProfileSyncScheduleOptions settings, IUtcClock clock, ILogger logger,
        CancellationToken cancellationToken)
    {
        if (!settings.Enabled)
        {
            logger.LogInformation("Scheduled profile sync due at {DueAtUtc:O} skipped: scheduling is disabled.",
                message.DueAtUtc);
            return;
        }

        var lateness = clock.UtcNow - message.DueAtUtc;
        if (lateness > TimeSpan.FromMinutes(settings.MaxLatenessMinutes))
        {
            logger.LogWarning("Scheduled profile sync due at {DueAtUtc:O} skipped: handled {LatenessMinutes:F0} minutes late.",
                message.DueAtUtc, lateness.TotalMinutes);
            return;
        }

        if (TimeOnly.FromDateTime(message.DueAtUtc.UtcDateTime) != settings.DailyTimeUtc)
        {
            logger.LogInformation("Scheduled profile sync due at {DueAtUtc:O} skipped: the daily time is now {DailyTimeUtc}.",
                message.DueAtUtc, settings.DailyTimeUtc);
            return;
        }

        var command = new SyncHikCentralProfiles(HikCentralSyncOrigin.Scheduled, null, settings.SystemActorEmail,
            ProfileSyncSchedule.SystemOriginIp, 0, $"scheduled-profile-sync-{message.DueAtUtc:yyyyMMddTHHmmssZ}",
            message.DueAtUtc);
        var outcome = await sync.RunAsync(command, cancellationToken);
        switch (outcome.ErrorCode)
        {
            case HikCentralProfileSyncOutcome.InProgress:
                logger.LogInformation("Scheduled profile sync due at {DueAtUtc:O} skipped: another sync is in progress.",
                    message.DueAtUtc);
                break;
            case HikCentralProfileSyncOutcome.AlreadyRecorded:
                logger.LogInformation("Scheduled profile sync due at {DueAtUtc:O} skipped: it already ran.",
                    message.DueAtUtc);
                break;
        }
    }
}

public sealed class HikCentralProfileSyncScheduleBootstrap(
    IHikCentralProfileSyncScheduler scheduler,
    IOptionsMonitor<HikCentralProfileSyncScheduleOptions> options,
    ILogger<HikCentralProfileSyncScheduleBootstrap> logger,
    TimeSpan? checkInterval = null) : IHostedService, IDisposable
{
    public static readonly TimeSpan DefaultCheckInterval = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private IDisposable? _subscription;
    private Task? _checks;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await ScheduleAsync(scheduler.ScheduleNextAsync, cancellationToken);
        _subscription = options.OnChange((_, _) => _ = ScheduleAsync(scheduler.ScheduleNextAsync, _stopping.Token));
        _checks = CheckPeriodicallyAsync(_stopping.Token);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _subscription?.Dispose();
        await _stopping.CancelAsync();
        if (_checks is not null)
            await _checks.WaitAsync(cancellationToken);
    }

    public void Dispose()
    {
        _subscription?.Dispose();
        _stopping.Dispose();
        _gate.Dispose();
    }

    private async Task CheckPeriodicallyAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(checkInterval ?? DefaultCheckInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
                await ScheduleAsync(scheduler.RestoreMissingAsync, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task ScheduleAsync(Func<CancellationToken, Task> schedule, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await schedule(cancellationToken);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError("Could not schedule the daily profile sync ({ErrorType}).", error.GetType().Name);
        }
        finally
        {
            _gate.Release();
        }
    }
}
