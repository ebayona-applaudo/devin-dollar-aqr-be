using AccessQr.SharedKernel.Audit;
using AccessQr.SharedKernel.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace AccessQr.SharedKernel.Persistence;

public abstract class ModuleDbContext(DbContextOptions options, string schema) : DbContext(options)
{
    public const string AuditSchema = "audit";
    public const string MigrationHistoryTable = "__EFMigrationsHistory";
    public const string AuditTable = "Records";

    protected virtual bool OwnsAuditRecords => false;

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
        optionsBuilder.AddInterceptors(AppendOnlyAuditInterceptor.Instance);

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        configurationBuilder.Conventions.Add(_ => new DomainKeyConvention());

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

    private sealed class DomainKeyConvention : IModelFinalizingConvention
    {
        public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder,
            IConventionContext<IConventionModelBuilder> context)
        {
            foreach (var entityType in modelBuilder.Metadata.GetEntityTypes())
            {
                var key = entityType.FindPrimaryKey();
                if (typeof(Entity).IsAssignableFrom(entityType.ClrType) &&
                    key?.Properties is [{ Name: nameof(Entity.Id) } id])
                    id.Builder.ValueGenerated(ValueGenerated.Never);
            }
        }
    }
}
