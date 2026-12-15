using AccessQr.Audit.Domain;
using AccessQr.Audit.Persistence;
using AccessQr.SharedKernel.Audit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Audit.Commands;

public sealed class LoginRecordWriter(AuditDbContext db) : ILoginRecordWriter
{
    public async Task RecordAsync(LoginRecordEntry entry, CancellationToken cancellationToken = default)
    {
        var record = new LoginRecord(entry);

        if (record.SessionId is not null)
        {
            var exists = await db.LoginRecords.AsNoTracking()
                .AnyAsync(r => r.SessionId == record.SessionId && r.ClientId == record.ClientId, cancellationToken);
            if (exists)
                return;
        }

        if (record.KeycloakEventId is not null)
        {
            var exists = await db.LoginRecords.AsNoTracking()
                .AnyAsync(r => r.KeycloakEventId == record.KeycloakEventId, cancellationToken);
            if (exists)
                return;
        }

        db.LoginRecords.Add(record);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when ((record.SessionId is not null || record.KeycloakEventId is not null)
            && exception.InnerException is SqlException { Number: 2601 or 2627 })
        {
            db.Entry(record).State = EntityState.Detached;
        }
    }
}
