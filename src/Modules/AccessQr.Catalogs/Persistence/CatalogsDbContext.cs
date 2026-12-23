using AccessQr.Catalogs.Domain;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Catalogs.Persistence;

public sealed class CatalogsDbContext(DbContextOptions<CatalogsDbContext> options)
    : ModuleDbContext(options, Schema)
{
    public const string Schema = "catalogs";

    public DbSet<VisitFormConfiguration> VisitFormConfigurations => Set<VisitFormConfiguration>();
    public DbSet<HikCentralProfile> HikCentralProfiles => Set<HikCentralProfile>();
    public DbSet<ProfileApprover> ProfileApprovers => Set<ProfileApprover>();
    internal DbSet<ApproverAccount> ApproverAccounts => Set<ApproverAccount>();
    public DbSet<Area> Areas => Set<Area>();
    public DbSet<ProfileArea> ProfileAreas => Set<ProfileArea>();
    public DbSet<HikCentralExemptProfileName> HikCentralExemptProfileNames => Set<HikCentralExemptProfileName>();
    public DbSet<HikCentralProfileSyncRun> HikCentralProfileSyncRuns => Set<HikCentralProfileSyncRun>();
    public DbSet<Building> Buildings => Set<Building>();
    public DbSet<RejectionReason> RejectionReasons => Set<RejectionReason>();

    internal Task ClearProfileApproversAsync(Guid profileId, CancellationToken cancellationToken) =>
        ProfileApprovers.Where(row => row.ProfileId == profileId).ExecuteDeleteAsync(cancellationToken);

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

        var profile = modelBuilder.Entity<HikCentralProfile>();
        profile.Property(row => row.HikCentralId).HasMaxLength(64);
        profile.HasIndex(row => row.HikCentralId).IsUnique();
        profile.Property(row => row.Name).HasMaxLength(32);
        profile.Property(row => row.Description).HasMaxLength(128);
        profile.Property(row => row.SyncState).HasMaxLength(24).HasConversion(
            state => state == HikCentralProfileSyncState.Active ? "ACTIVE" : "DELETED_IN_HIKCENTRAL",
            state => state == "ACTIVE" ? HikCentralProfileSyncState.Active : HikCentralProfileSyncState.DeletedInHikCentral);
        profile.HasIndex(row => new { row.SyncState, row.Name });

        modelBuilder.Entity<ApproverAccount>().ToTable("Users", "identity_access", table => table.ExcludeFromMigrations());
        var approver = modelBuilder.Entity<ProfileApprover>();
        approver.Property(row => row.Role).HasConversion<string>().HasMaxLength(6);
        approver.HasIndex(row => new { row.ProfileId, row.Role }).IsUnique();
        approver.HasOne<HikCentralProfile>().WithMany().HasForeignKey(row => row.ProfileId);
        approver.HasIndex(row => row.UserId);

        var area = modelBuilder.Entity<Area>();
        area.Property(row => row.Id).ValueGeneratedNever();
        area.Property(row => row.Name).HasMaxLength(Area.MaxNameLength).UseCollation(ListQuery.TextCollation);
        area.HasIndex(row => row.Name).IsUnique();
        var profileArea = modelBuilder.Entity<ProfileArea>();
        profileArea.HasKey(row => new { row.ProfileId, row.AreaId });
        profileArea.HasOne<HikCentralProfile>().WithMany().HasForeignKey(row => row.ProfileId)
            .OnDelete(DeleteBehavior.NoAction);
        profileArea.HasOne<Area>().WithMany().HasForeignKey(row => row.AreaId)
            .OnDelete(DeleteBehavior.NoAction);

        var exemptName = modelBuilder.Entity<HikCentralExemptProfileName>();
        exemptName.Property(row => row.Name).HasMaxLength(32).UseCollation("Latin1_General_100_CI_AS");
        exemptName.HasIndex(row => row.Name).IsUnique();

        var syncRun = modelBuilder.Entity<HikCentralProfileSyncRun>();
        syncRun.Property(row => row.Origin).HasMaxLength(9).HasConversion(
            origin => origin == HikCentralSyncOrigin.Manual ? "MANUAL" : "SCHEDULED",
            origin => origin == "MANUAL" ? HikCentralSyncOrigin.Manual : HikCentralSyncOrigin.Scheduled);
        syncRun.Property(row => row.Result).HasMaxLength(7).HasConversion(
            result => result == HikCentralSyncResult.Success ? "SUCCESS" : "ERROR",
            result => result == "SUCCESS" ? HikCentralSyncResult.Success : HikCentralSyncResult.Error);
        syncRun.Property(row => row.ActorEmail).HasMaxLength(256);
        syncRun.Property(row => row.OriginIp).HasMaxLength(45);
        syncRun.Property(row => row.ErrorCode).HasMaxLength(128);
        syncRun.HasIndex(row => new { row.Result, row.EndedAt });

        var reason = modelBuilder.Entity<RejectionReason>();
        reason.Property(row => row.Code).HasMaxLength(100);
        reason.Property(row => row.Name).HasMaxLength(200);
        reason.HasIndex(row => row.Code).IsUnique();
        reason.HasIndex(row => row.Order).IsUnique();
    }
}
