using AccessQr.Audit.Domain;
using AccessQr.Audit.Persistence;
using AccessQr.IdentityAccess.Commands;
using AccessQr.IdentityAccess.Persistence;
using AccessQr.SharedKernel.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AccessQr.Api.Authentication;

public sealed class PasswordLinkLoginAudit : IPasswordLinkLoginAudit
{
    public async Task AppendAsync(IdentityAccessDbContext producer, LoginRecordEntry entry, CancellationToken ct)
    {
        var transaction = producer.Database.CurrentTransaction
            ?? throw new InvalidOperationException("Login audit writes require the password change transaction.");
        var options = new DbContextOptionsBuilder<AuditDbContext>()
            .UseSqlServer(producer.Database.GetDbConnection()).Options;
        await using var audit = new AuditDbContext(options);
        await audit.Database.UseTransactionAsync(transaction.GetDbTransaction(), ct);
        audit.LoginRecords.Add(new LoginRecord(entry));
        await audit.SaveChangesAsync(ct);
    }
}
