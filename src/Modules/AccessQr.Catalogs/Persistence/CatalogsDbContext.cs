using AccessQr.Catalogs.Domain;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Catalogs.Persistence;

public sealed class CatalogsDbContext(DbContextOptions<CatalogsDbContext> options)
    : ModuleDbContext(options, Schema)
{
    public const string Schema = "catalogs";

    public DbSet<VisitFormConfiguration> VisitFormConfigurations => Set<VisitFormConfiguration>();
    public DbSet<RejectionReason> RejectionReasons => Set<RejectionReason>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        var configuration = modelBuilder.Entity<VisitFormConfiguration>();
        configuration.Property(row => row.Version).IsConcurrencyToken();
        configuration.Property(row => row.MaxVisitorsPerRequest)
            .HasDefaultValue(VisitFormConfiguration.DefaultMaxVisitorsPerRequest);
        configuration.HasMany(row => row.Fields).WithOne().HasForeignKey(field => field.ConfigurationId);
        var field = modelBuilder.Entity<VisitFormField>();
        field.ToTable("VisitFormFields");
        field.Property(row => row.Section).HasMaxLength(30);
        field.Property(row => row.Key).HasMaxLength(100);
        field.Property(row => row.Name).HasMaxLength(200);
        field.Property(row => row.Type).HasMaxLength(50);
        field.HasIndex(row => new { row.ConfigurationId, row.Key }).IsUnique();
        var reason = modelBuilder.Entity<RejectionReason>();
        reason.Property(row => row.Code).HasMaxLength(100);
        reason.Property(row => row.Name).HasMaxLength(200);
        reason.HasIndex(row => row.Code).IsUnique();
        reason.HasIndex(row => row.Order).IsUnique();
    }
}
