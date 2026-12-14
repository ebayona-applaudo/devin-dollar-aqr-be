using AccessQr.SharedKernel.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AccessQr.SharedKernel.Persistence;

internal sealed class AppendOnlyAuditInterceptor : SaveChangesInterceptor
{
    internal static readonly AppendOnlyAuditInterceptor Instance = new();

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        RejectAuditEdits(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        RejectAuditEdits(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private static void RejectAuditEdits(DbContext? context)
    {
        if (context is null) return;
        context.ChangeTracker.DetectChanges();
        if (context.ChangeTracker.Entries<IAppendOnlyRecord>()
            .Any(entry => entry.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Audit records are append-only.");
    }
}
