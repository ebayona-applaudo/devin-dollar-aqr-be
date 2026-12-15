using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json;
using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Errors;
using AccessQr.SharedKernel.Persistence;
using AccessQr.SharedKernel.Time;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace AccessQr.SharedKernel.Csv;

public sealed class ExportOptions
{
    public const string Section = "Export";

    [Range(1, int.MaxValue)]
    public int MaxRows { get; init; } = 943_718;

    [Range(1, int.MaxValue)]
    public int TimeoutSeconds { get; init; } = 60;
}

public sealed record CsvExport<T>(string Module, string? Tab, IReadOnlyList<CsvColumn<T>> Columns)
{
    public string AuditAction { get; init; } = $"{Module.ToUpperInvariant()}_CSV_EXPORT";
}

public sealed class CsvExporter(IOptions<ExportOptions> options, UserTimeOffset offset, IAuditWriter audit)
{
    private static readonly string[] IgnoredParameters = ["page", "pageSize"];

    public async Task<IResult> ExportAsync<T>(HttpContext context, ModuleDbContext auditContext,
        IOrderedQueryable<T> rows, CsvExport<T> export, CancellationToken cancellationToken)
    {
        var buffer = new FileBufferingWriteStream();
        context.Response.RegisterForDisposeAsync(buffer);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.TimeoutSeconds));

        int count;
        try
        {
            if (await rows.CountAsync(timeout.Token) > options.Value.MaxRows)
                throw new ExportTooLargeException();
            count = await CsvFile.WriteAsync(buffer, export.Columns, rows.AsAsyncEnumerable(), offset, timeout.Token);
        }
        catch (Exception) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new ExportTimeoutException();
        }

        var parameters = context.Request.Query
            .Where(pair => !IgnoredParameters.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value.ToArray());
        var details = JsonSerializer.Serialize(new { list = export.Module, tab = export.Tab, parameters, rowCount = count });
        audit.Append(auditContext, new AuditChange(context.User.FindFirstValue("sub") ?? AuditChange.SystemActor,
            export.AuditAction, "CsvExport", export.Module, null, details,
            context.Connection.RemoteIpAddress?.ToString(), context.TraceIdentifier));
        await auditContext.SaveChangesAsync(cancellationToken);

        return new CsvFileResult(buffer, CsvFile.FileName(export.Module, export.Tab, offset));
    }

    private sealed class CsvFileResult(FileBufferingWriteStream content, string fileName) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            var disposition = new ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName(fileName);
            context.Response.ContentType = "text/csv; charset=utf-8";
            context.Response.Headers.ContentDisposition = disposition.ToString();
            await content.DrainBufferAsync(context.Response.Body, context.RequestAborted);
        }
    }
}
