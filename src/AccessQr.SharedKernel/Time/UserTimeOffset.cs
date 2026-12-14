using System.Globalization;

namespace AccessQr.SharedKernel.Time;

public sealed class UserTimeOffset(int hours, IUtcClock clock)
{
    public int Hours { get; } = hours;

    private TimeSpan Offset => TimeSpan.FromHours(Hours);

    public DateTimeOffset ToLocalTime(DateTimeOffset utc) => utc.ToOffset(Offset);

    public (DateTimeOffset StartUtc, DateTimeOffset EndUtc) ToUtcDateRange(DateOnly start, DateOnly end) =>
        (new DateTimeOffset(start.ToDateTime(TimeOnly.MinValue), Offset).ToUniversalTime(),
         new DateTimeOffset(end.ToDateTime(new TimeOnly(23, 59, 59, 999)), Offset).ToUniversalTime());

    public string FormatCsv(DateTimeOffset utc) =>
        ToLocalTime(utc).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public string FormatExportTimestamp() =>
        ToLocalTime(clock.UtcNow).ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
}
