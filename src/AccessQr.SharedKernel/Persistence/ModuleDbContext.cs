using AccessQr.SharedKernel.Audit;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.SharedKernel.Persistence;

public abstract class ModuleDbContext(DbContextOptions options, string schema) : DbContext(options)
{
    public const string AuditSchema = "audit";
    public const string MigrationHistoryTable = "__EFMigrationsHistory";
    public const string AuditTable = "Records";

    protected virtual bool OwnsAuditRecords => false;

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
        optionsBuilder.AddInterceptors(AppendOnlyAuditInterceptor.Instance);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(schema);
        var audit = modelBuilder.Entity<AuditRecord>();
        audit.ToTable(AuditTable, AuditSchema, table => table.ExcludeFromMigrations(!OwnsAuditRecords));
        audit.Property(record => record.Actor).HasMaxLength(256);
        audit.Property(record => record.Action).HasMaxLength(128);
        audit.Property(record => record.EntityType).HasMaxLength(128);
        audit.Property(record => record.EntityId).HasMaxLength(256);
        audit.Property(record => record.IpAddress).HasMaxLength(45);
        audit.Property(record => record.CorrelationId).HasMaxLength(128);
    }
}
