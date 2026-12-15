using AccessQr.Catalogs.Domain;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Catalogs.Persistence;

public sealed class CatalogsDbContext(DbContextOptions<CatalogsDbContext> options)
    : ModuleDbContext(options, Schema)
{
    public const string Schema = "catalogs";

    public DbSet<VisitFormConfiguration> VisitFormConfigurations => Set<VisitFormConfiguration>();
    public DbSet<Building> Buildings => Set<Building>();
    public DbSet<RejectionReason> RejectionReasons => Set<RejectionReason>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        var building = modelBuilder.Entity<Building>();
        building.Property(row => row.Code).HasMaxLength(32);
        building.Property<long>("CodeNumber").HasComputedColumnSql("CONVERT(bigint, SUBSTRING([Code], 4, 29))", stored: true);
        building.Property(row => row.Name).HasMaxLength(100);
        building.Property(row => row.Address).HasMaxLength(200);
        building.Property(row => row.Status).HasConversion<string>().HasMaxLength(8).IsConcurrencyToken();
        building.Property(row => row.ArchivedAt).IsConcurrencyToken();
        building.Property(row => row.ActiveTenantCount).HasDefaultValue(0);
        building.HasIndex(row => row.Code).IsUnique();
        building.HasIndex(row => new { row.ArchivedAt, row.Status, row.Name });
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
