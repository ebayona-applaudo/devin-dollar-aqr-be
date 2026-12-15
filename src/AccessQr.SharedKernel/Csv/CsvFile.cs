using System.Globalization;
using System.Text;
using AccessQr.SharedKernel.Time;
using CsvHelper;
using CsvHelper.Configuration;

namespace AccessQr.SharedKernel.Csv;

public sealed record CsvColumn<T>(string Header, Func<T, object?> Value);

public static class CsvFile
{
    public static Encoding Encoding { get; } = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    public static CsvConfiguration Configuration { get; } = new(CultureInfo.InvariantCulture)
    {
        Delimiter = ",",
        NewLine = "\r\n",
        HasHeaderRecord = true,
        InjectionOptions = InjectionOptions.Escape,
        InjectionCharacters = ['=', '+', '-', '@'],
        InjectionEscapeCharacter = '\'',
        ShouldQuote = args => ConfigurationFunctions.ShouldQuote(args) || args.Field?.IndexOfAny(['\r', '\n']) >= 0
    };

    public static string FileName(string module, string? tab, UserTimeOffset offset) =>
        string.IsNullOrEmpty(tab)
            ? $"{module}_{offset.FormatExportTimestamp()}.csv"
            : $"{module}_{tab}_{offset.FormatExportTimestamp()}.csv";

    public static async Task<int> WriteAsync<T>(Stream destination, IReadOnlyList<CsvColumn<T>> columns,
        IAsyncEnumerable<T> rows, UserTimeOffset offset, CancellationToken cancellationToken)
    {
        await using var csv = new CsvWriter(new StreamWriter(destination, Encoding, leaveOpen: true), Configuration);
        foreach (var column in columns)
            csv.WriteField(column.Header);
        await csv.NextRecordAsync();

        var count = 0;
        await foreach (var row in rows.WithCancellation(cancellationToken))
        {
            foreach (var column in columns)
                csv.WriteField(Format(column.Value(row), offset));
            await csv.NextRecordAsync();
            count++;
        }
        await csv.FlushAsync();
        return count;
    }

    private static string Format(object? value, UserTimeOffset offset) => value switch
    {
        null => "",
        DateTimeOffset utc => offset.FormatCsv(utc),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };
}
