using AccessQr.Notifications.Domain;
using AccessQr.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AccessQr.Notifications.Persistence;

public sealed class NotificationsDbContext(DbContextOptions<NotificationsDbContext> options)
    : ModuleDbContext(options, Schema)
{
    public const string Schema = "notifications";

    public DbSet<NotificationTemplate> Templates => Set<NotificationTemplate>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<NotificationAttempt> Attempts => Set<NotificationAttempt>();
    internal DbSet<EmailOutage> EmailOutages => Set<EmailOutage>();
    internal DbSet<AdminAlertClaim> AdminAlertClaims => Set<AdminAlertClaim>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        var typeCode = new ValueConverter<NotificationType, string>(
            type => NotificationTypeCode.For(type), code => NotificationTypeCode.Parse(code));
        var template = modelBuilder.Entity<NotificationTemplate>();
        template.Property(item => item.Type).HasConversion(typeCode).HasMaxLength(64);
        template.Property(item => item.Author).HasMaxLength(256);
        template.HasIndex(item => new { item.Type, item.Version }).IsUnique();

        var notification = modelBuilder.Entity<Notification>();
        notification.Property(item => item.Type).HasConversion(typeCode).HasMaxLength(64);
        notification.Property(item => item.Status).HasConversion<string>().HasMaxLength(24);
        notification.Property(item => item.Recipient).HasMaxLength(256);
        notification.Property(item => item.ProtectedData);
        notification.Property(item => item.Actor).HasMaxLength(256);
        notification.Property(item => item.Trigger).HasMaxLength(128);
        notification.Property(item => item.CorrelationId).HasMaxLength(128);
        notification.Property(item => item.IpAddress).HasMaxLength(45);
        notification.Property(item => item.Reason).HasMaxLength(64);
        notification.Property(item => item.IdempotencyKey).HasMaxLength(128);
        notification.HasIndex(item => item.IdempotencyKey).IsUnique().HasFilter("[IdempotencyKey] IS NOT NULL");
        notification.Property(item => item.DirectoryPersonId);
        notification.HasIndex(item => new { item.DirectoryPersonId, item.Status });
        notification.HasOne<NotificationTemplate>().WithMany().HasForeignKey(item => item.TemplateId)
            .OnDelete(DeleteBehavior.Restrict);

        var attempt = modelBuilder.Entity<NotificationAttempt>();
        attempt.Property(item => item.Type).HasConversion(typeCode).HasMaxLength(64);
        attempt.Property(item => item.Recipient).HasMaxLength(256);
        attempt.Property(item => item.Trigger).HasMaxLength(128);
        attempt.Property(item => item.Error).HasMaxLength(64);
        attempt.Ignore(item => item.Result);
        attempt.HasOne<Notification>().WithMany().HasForeignKey(item => item.NotificationId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<EmailOutage>().ToTable("EmailOutages");
        var claim = modelBuilder.Entity<AdminAlertClaim>();
        claim.HasKey(item => item.Key);
        claim.Property(item => item.Key).HasMaxLength(160);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        VerifyAppendOnlyRecords();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        VerifyAppendOnlyRecords();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void VerifyAppendOnlyRecords()
    {
        if (ChangeTracker.Entries().Any(entry => entry.Entity is NotificationTemplate or NotificationAttempt
            && entry.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Notification templates and attempts are append-only.");
    }
}
