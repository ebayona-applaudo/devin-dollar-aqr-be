using AccessQr.Catalogs.Commands;
using AccessQr.Catalogs.Domain;
using AccessQr.SharedKernel.Time;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class ScheduledProfileSyncTests
{
    private static readonly DateTimeOffset Due = new(2026, 12, 10, 2, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("2026-12-10T03:00:00Z", "2026-12-11T02:00:00Z")]
    [InlineData("2026-12-10T01:59:59Z", "2026-12-10T02:00:00Z")]
    [InlineData("2026-12-10T02:00:00Z", "2026-12-11T02:00:00Z")]
    [InlineData("2026-12-09T22:00:00-06:00", "2026-12-11T02:00:00Z")]
    public void Next_occurrence_is_the_following_daily_time_in_utc(string now, string expected)
    {
        var next = ProfileSyncSchedule.NextOccurrenceUtc(DateTimeOffset.Parse(now), new TimeOnly(2, 0));

        Assert.Equal(DateTimeOffset.Parse(expected), next);
        Assert.Equal(TimeSpan.Zero, next.Offset);
    }

    [Fact]
    public async Task Timely_occurrence_runs_the_manual_use_case_as_the_system_actor()
    {
        var sync = new RecordingSync();
        var scheduler = new CountingScheduler();

        await HandleAsync(sync, scheduler, Due.AddMinutes(1));

        var command = Assert.Single(sync.Commands);
        Assert.Equal(HikCentralSyncOrigin.Scheduled, command.Origin);
        Assert.Null(command.ActorUserId);
        Assert.Equal("system@accessqr", command.ActorEmail);
        Assert.Equal("system", command.OriginIp);
        Assert.Equal(0, command.OffsetHours);
        Assert.Equal(Due, command.ScheduledFor);
        Assert.Equal(1, scheduler.Calls);
    }

    [Fact]
    public async Task Occurrence_handled_after_the_lateness_window_is_skipped_and_rescheduled()
    {
        var sync = new RecordingSync();
        var scheduler = new CountingScheduler();

        await HandleAsync(sync, scheduler, Due.AddMinutes(30));

        Assert.Empty(sync.Commands);
        Assert.Equal(1, scheduler.Calls);
    }

    [Fact]
    public async Task Occurrence_superseded_by_a_new_daily_time_is_skipped_and_rescheduled()
    {
        var sync = new RecordingSync();
        var scheduler = new CountingScheduler();

        await HandleAsync(sync, scheduler, Due.AddMinutes(1),
            new HikCentralProfileSyncScheduleOptions { DailyTimeUtc = new TimeOnly(3, 0) });

        Assert.Empty(sync.Commands);
        Assert.Equal(1, scheduler.Calls);
    }

    [Fact]
    public async Task Failing_sync_is_contained_and_the_next_occurrence_is_scheduled()
    {
        var scheduler = new CountingScheduler();

        await HandleAsync(new RecordingSync(fail: true), scheduler, Due.AddMinutes(1));

        Assert.Equal(1, scheduler.Calls);
    }

    [Fact]
    public async Task Disabled_schedule_never_starts_a_sync()
    {
        var sync = new RecordingSync();

        await HandleAsync(sync, new CountingScheduler(), Due, new HikCentralProfileSyncScheduleOptions { Enabled = false });

        Assert.Empty(sync.Commands);
    }

    private static Task HandleAsync(RecordingSync sync, CountingScheduler scheduler, DateTimeOffset now,
        HikCentralProfileSyncScheduleOptions? options = null) =>
        RunScheduledProfileSyncHandler.Handle(new RunScheduledProfileSync(Due), sync, scheduler,
            new FixedOptions(options ?? new HikCentralProfileSyncScheduleOptions()), new FixedClock(now),
            NullLogger<RunScheduledProfileSync>.Instance, CancellationToken.None);

    private sealed class RecordingSync(bool fail = false) : IHikCentralProfileSync
    {
        public List<SyncHikCentralProfiles> Commands { get; } = [];

        public Task<HikCentralProfileSyncOutcome> RunAsync(SyncHikCentralProfiles command,
            CancellationToken cancellationToken)
        {
            Commands.Add(command);
            return fail
                ? throw new InvalidOperationException("sync failed")
                : Task.FromResult(new HikCentralProfileSyncOutcome(null, null));
        }
    }

    private sealed class CountingScheduler : IHikCentralProfileSyncScheduler
    {
        public int Calls { get; private set; }

        public Task ScheduleNextAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Task.CompletedTask;
        }

        public Task RestoreMissingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FixedOptions(HikCentralProfileSyncScheduleOptions value)
        : IOptionsMonitor<HikCentralProfileSyncScheduleOptions>
    {
        public HikCentralProfileSyncScheduleOptions CurrentValue => value;
        public HikCentralProfileSyncScheduleOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<HikCentralProfileSyncScheduleOptions, string?> listener) => null;
    }

    private sealed class FixedClock(DateTimeOffset now) : IUtcClock
    {
        public DateTimeOffset UtcNow => now;
    }
}
