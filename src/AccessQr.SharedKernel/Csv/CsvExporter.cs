using System.ComponentModel.DataAnnotations;
using System.Runtime.CompilerServices;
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
    public bool AuditFailures { get; init; }
    public IReadOnlyCollection<string>? AuditParameterNames { get; init; }
}

public sealed class CsvExporter(IOptions<ExportOptions> options, UserTimeOffset offset, IAuditWriter audit)
{
    private static readonly string[] IgnoredParameters = ["page", "pageSize"];

    public Task<IResult> ExportAsync<T>(HttpContext context, ModuleDbContext auditContext,
        IOrderedQueryable<T> rows, CsvExport<T> export, CancellationToken cancellationToken) =>
        ExportAsync(context, auditContext,
            async token => (await rows.CountAsync(token), rows.AsAsyncEnumerable()), export, cancellationToken);

    public async Task<IResult> ExportAsync<T>(HttpContext context, ModuleDbContext auditContext,
        Func<CancellationToken, Task<(int Count, IAsyncEnumerable<T> Rows)>> prepare,
        CsvExport<T> export, CancellationToken cancellationToken)
    {
        var buffer = new FileBufferingWriteStream();
        context.Response.RegisterForDisposeAsync(buffer);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.TimeoutSeconds));

        int count;
        try
        {
            var (total, rows) = await prepare(timeout.Token);
            if (total > options.Value.MaxRows)
                throw new ExportTooLargeException();
            count = await CsvFile.WriteAsync(buffer, export.Columns,
                LimitRows(rows, options.Value.MaxRows, timeout.Token), offset, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
        }
        catch (Exception) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            if (export.AuditFailures)
                await AppendAuditAsync(context, auditContext, export, 0, "TIMEOUT", CancellationToken.None);
            throw new ExportTimeoutException();
        }
        catch (Exception exception) when (export.AuditFailures)
        {
            await AppendAuditAsync(context, auditContext, export, 0,
                exception is ExportTooLargeException ? "TOO_LARGE" : "ERROR", CancellationToken.None);
            throw;
        }

        await AppendAuditAsync(context, auditContext, export, count,
            export.AuditFailures ? "SUCCESS" : null, export.AuditFailures ? CancellationToken.None : cancellationToken);
        return new CsvFileResult(buffer, CsvFile.FileName(export.Module, export.Tab, offset));
    }

    private async Task AppendAuditAsync<T>(HttpContext context, ModuleDbContext auditContext, CsvExport<T> export,
        int count, string? result, CancellationToken cancellationToken)
    {
        var parameters = context.Request.Query
            .Where(pair => !IgnoredParameters.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
            .Where(pair => export.AuditParameterNames?.Contains(pair.Key, StringComparer.OrdinalIgnoreCase) ?? true)
            .ToDictionary(pair => pair.Key, pair => pair.Value.ToArray());
        var details = result is null
            ? JsonSerializer.Serialize(new { list = export.Module, tab = export.Tab, parameters, rowCount = count })
            : JsonSerializer.Serialize(new { list = export.Module, tab = export.Tab, parameters, rowCount = count, result });
        audit.Append(auditContext, new AuditChange(context.User.FindFirstValue("sub") ?? AuditChange.SystemActor,
            export.AuditAction, "CsvExport", export.Module, null, details,
            context.Connection.RemoteIpAddress?.ToString(), context.TraceIdentifier));
        await auditContext.SaveChangesAsync(cancellationToken);
    }

    private static async IAsyncEnumerable<T> LimitRows<T>(IAsyncEnumerable<T> rows, int maxRows,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var count = 0;
        await foreach (var row in rows.WithCancellation(cancellationToken))
        {
            if (count++ == maxRows)
                throw new ExportTooLargeException();
            yield return row;
        }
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
