using AccessQr.SharedKernel.Time;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class UserTimeOffsetTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 20, 30, 0, TimeSpan.Zero);
    private readonly UserTimeOffset _offset = new(-6, new FixedClock());

    [Fact]
    public void Date_filter_includes_both_ends_of_the_local_date_range()
    {
        var day = new DateOnly(2026, 12, 9);
        var (startUtc, endUtc) = _offset.ToUtcDateRange(day, day);

        Assert.Equal(new DateTimeOffset(2026, 12, 9, 6, 0, 0, TimeSpan.Zero), startUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 5, 59, 59, 999, TimeSpan.Zero), endUtc);
        Assert.Equal(endUtc.AddDays(1), _offset.ToUtcDateRange(day, day.AddDays(1)).EndUtc);
    }

    [Fact]
    public void Csv_content_uses_the_local_day_and_fixed_format()
    {
        var utc = new DateTimeOffset(2026, 12, 10, 3, 30, 0, TimeSpan.Zero);

        Assert.Equal("2026-12-09 21:30:00", _offset.FormatCsv(utc));
    }

    [Fact]
    public void Export_timestamp_uses_the_current_local_time()
    {
        Assert.Equal("20261209_143000", _offset.FormatExportTimestamp());
    }

    private sealed class FixedClock : IUtcClock
    {
        public DateTimeOffset UtcNow => Now;
    }
}
