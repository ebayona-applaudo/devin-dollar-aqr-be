using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using CsvHelper;
using Xunit;

namespace AccessQr.IntegrationTests;

/// <summary>Shared checks for every list export: BOM, header, row order, formula escaping and file name.</summary>
public static class CsvExportAssert
{
    public static readonly string[] FormulaInjectionValues = ["=SUM(A1:A2)", "+cmd", "-2+3", "@SUM(A1)"];
    public const string SafeValue = "Torre 1";

    public static string Escaped(string value) =>
        value.Length > 0 && "=+-@".Contains(value[0]) ? $"'{value}" : value;

    public static async Task<(string FileName, string[][] Rows)> ReadAsync(HttpResponseMessage response, string fileNamePrefix,
        params string[] header)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
        var fileName = response.Content.Headers.ContentDisposition?.FileNameStar;
        Assert.NotNull(fileName);
        Assert.Matches(new Regex($"^{Regex.Escape(fileNamePrefix)}_\\d{{8}}_\\d{{6}}\\.csv$"), fileName);

        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(Encoding.UTF8.Preamble.ToArray(), bytes[..3]);
        var text = Encoding.UTF8.GetString(bytes[3..]);
        Assert.EndsWith("\r\n", text);
        Assert.DoesNotMatch("[^\r]\n", text);
        using var csv = new CsvReader(new StringReader(text), CultureInfo.InvariantCulture);
        var lines = new List<string[]>();
        while (await csv.ReadAsync())
            lines.Add(csv.Parser.Record!);
        Assert.Equal(header, lines[0]);
        return (fileName, lines[1..].ToArray());
    }
}
