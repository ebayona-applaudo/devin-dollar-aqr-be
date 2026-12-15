using AccessQr.Audit.Domain;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccessQr.Audit.Persistence;

public sealed class AuditDbContext(DbContextOptions<AuditDbContext> options)
    : ModuleDbContext(options, Schema)
{
    public const string Schema = "audit";
    public const string LoginRecordsTable = "LoginRecords";
    public const string KeycloakEventCursorsTable = "KeycloakEventCursors";
    public const string AppDatabaseRole = "accessqr_app";
    public const string PurgeDatabaseRole = "accessqr_audit_purge";

    protected override bool OwnsAuditRecords => true;

    public DbSet<LoginRecord> LoginRecords => Set<LoginRecord>();
    public DbSet<KeycloakEventCursor> KeycloakEventCursors => Set<KeycloakEventCursor>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        var login = modelBuilder.Entity<LoginRecord>();
        login.ToTable(LoginRecordsTable, Schema);
        login.Property(r => r.SessionId).HasMaxLength(128);
        login.Property(r => r.ClientId).HasMaxLength(128);
        login.Property(r => r.Email).HasMaxLength(256);
        login.Property(r => r.RolesJson).HasMaxLength(4000);
        login.Property(r => r.Platform).HasMaxLength(32);
        login.Property(r => r.AuthenticationMethod).HasMaxLength(32);
        login.Property(r => r.Company).HasMaxLength(256);
        login.Property(r => r.IpAddress).HasMaxLength(45);
        login.Property(r => r.Result).HasMaxLength(64);
        login.Property(r => r.UserAgent).HasMaxLength(512).HasDefaultValue("unknown");
        login.Property(r => r.KeycloakEventId).HasMaxLength(128);
        login.Property(r => r.FailedAttempts).HasColumnName("failed_attempts");
        login.Property(r => r.UnlockCause).HasColumnName("unlock_cause").HasMaxLength(16);
        login.HasIndex(r => new { r.SessionId, r.ClientId })
            .IsUnique()
            .HasFilter("[SessionId] IS NOT NULL");
        login.HasIndex(r => r.KeycloakEventId)
            .IsUnique()
            .HasFilter("[KeycloakEventId] IS NOT NULL");
        login.HasIndex(r => r.OccurredAtUtc);
        login.HasIndex(r => new { r.Platform, r.Result, r.OccurredAtUtc });

        var cursor = modelBuilder.Entity<KeycloakEventCursor>();
        cursor.ToTable(KeycloakEventCursorsTable, Schema);
        cursor.HasKey(c => c.ClientId);
        cursor.Property(c => c.ClientId).HasMaxLength(128);
    }
}
