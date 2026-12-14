using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Audit.Persistence;

public sealed class AuditDbContext(DbContextOptions<AuditDbContext> options)
    : ModuleDbContext(options, Schema)
{
    public const string Schema = "audit";

    protected override bool OwnsAuditRecords => true;
}
