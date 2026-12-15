using System.Text;
using AccessQr.SharedKernel.Csv;
using AccessQr.SharedKernel.Time;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class CsvFileTests
{
    private static readonly UserTimeOffset Offset = new(-6, new FixedClock());

    [Fact]
    public async Task Writes_utf8_bom_header_crlf_rows_local_dates_and_escaped_formulas()
    {
        using var stream = new MemoryStream();
        CsvColumn<(string Name, DateTimeOffset? At, int Count)>[] columns =
        [
            new("Nombre", row => row.Name), new("Fecha", row => row.At), new("Cantidad", row => row.Count)
        ];
        var rows = new[]
        {
            ("=SUM(A1)", (DateTimeOffset?)new DateTimeOffset(2026, 12, 10, 3, 30, 0, TimeSpan.Zero), 1),
            ("+cmd", null, -2), ("-2+3", null, 0), ("@SUM(A1)", null, 0), ("Torre 1", null, 1500),
            ("Ñandú, \"Sur\"", null, 0), ("Línea 1\nLínea 2", null, 0), ("Torre\rNorte", null, 0)
        }.ToAsyncEnumerable();

        var count = await CsvFile.WriteAsync(stream, columns, rows, Offset, CancellationToken.None);

        var bytes = stream.ToArray();
        Assert.Equal(8, count);
        Assert.Equal(Encoding.UTF8.Preamble.ToArray(), bytes[..3]);
        Assert.Equal(
            "Nombre,Fecha,Cantidad\r\n" +
            "\"'=SUM(A1)\",2026-12-09 21:30:00,1\r\n" +
            "\"'+cmd\",,\"'-2\"\r\n" +
            "\"'-2+3\",,0\r\n" +
            "\"'@SUM(A1)\",,0\r\n" +
            "Torre 1,,1500\r\n" +
            "\"Ñandú, \"\"Sur\"\"\",,0\r\n" +
            "\"Línea 1\nLínea 2\",,0\r\n" +
            "\"Torre\rNorte\",,0\r\n",
            Encoding.UTF8.GetString(bytes[3..]));
    }

    [Theory]
    [InlineData("Roles", "Activos", "Roles_Activos_20261209_143000.csv")]
    [InlineData("Bitacora", null, "Bitacora_20261209_143000.csv")]
    public void File_name_uses_module_optional_tab_and_local_time(string module, string? tab, string expected) =>
        Assert.Equal(expected, CsvFile.FileName(module, tab, Offset));

    private sealed class FixedClock : IUtcClock
    {
        public DateTimeOffset UtcNow => new(2026, 12, 9, 20, 30, 0, TimeSpan.Zero);
    }
}
